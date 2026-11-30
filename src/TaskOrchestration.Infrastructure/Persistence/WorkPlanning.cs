using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed record WorkPlan(WorkItemKind Kind, string IdempotencyKey, JsonElement Payload, Guid? TaskId = null,
    Guid? AgentProfileId = null, Guid? ProjectId = null, Guid? RunId = null, DateTimeOffset? AvailableAtUtc = null, int Generation = 1);
public sealed record WorkTransition(TaskStatus? TaskStatus, WorkPlan[] NextWork);

// Stage policies run inside a short DB transaction and must never perform external I/O.
public interface IWorkCompletionPolicy
{
    WorkTransition Plan(WorkItemDto work, CompleteWorkRequest completion);
}

public sealed class DiagnosticCompletionPolicy : IWorkCompletionPolicy
{
    public WorkTransition Plan(WorkItemDto work, CompleteWorkRequest completion)
    {
        if (work.Kind is not (WorkItemKind.ProbeAgent or WorkItemKind.QueryBranches))
            throw new DomainException("work_kind_not_implemented", "This stage has no completion policy yet.", 409);
        return new(null, []);
    }
}

public sealed class OrchestrationCompletionPolicy : IWorkCompletionPolicy
{
    public WorkTransition Plan(WorkItemDto work, CompleteWorkRequest completion)
    {
        if (work.Kind is WorkItemKind.ProbeAgent or WorkItemKind.QueryBranches)
            return new(null, []);
        throw new DomainException("work_kind_not_implemented", "Orchestration transitions must run through PlanAsync.", 409);
    }

    internal static async Task<WorkTransition> PlanAsync(OrchestrationDbContext db, WorkItemRecord work, CompleteWorkRequest completion,
        DateTimeOffset now, CancellationToken ct)
    {
        if (work.TaskId is not { } taskId) return new(null, []);
        var task = await db.Tasks.FindAsync([taskId], ct) ?? throw ConfigurationService.NotFound("Task");
        var run = work.RunId is { } runId ? await db.Runs.FindAsync([runId], ct) : null;

        if (completion.Status == WorkItemStatus.Cancelled || task.CancellationRequested)
        {
            if (run is not null) { run.Status = RunStatus.Cancelled; run.FinishedAtUtc = now; }
            task.CancellationRequested = false;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.cancelled", new { work.Kind }, now);
            return new(TaskStatus.Cancelled, []);
        }

        if (work.Kind == WorkItemKind.Dispatch)
            return await PlanDispatchAsync(db, task, work, run, completion, now, ct);
        if (work.Kind == WorkItemKind.Execute)
            return await PlanExecuteAsync(db, task, work, run, completion, now, ct);
        if (work.Kind == WorkItemKind.Validate)
        {
            if (completion.Status == WorkItemStatus.Failed)
            {
                task.WaitingReason = completion.Error?.Detail ?? "验证失败";
                task.UpdatedAtUtc = now;
                AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { message = task.WaitingReason }, now);
                return new(TaskStatus.Failed, []);
            }
            return new(TaskStatus.Ready, []);
        }

        return new(null, []);
    }

    private static async Task<WorkTransition> PlanDispatchAsync(OrchestrationDbContext db, TaskRecord task, WorkItemRecord work,
        RunRecord? run, CompleteWorkRequest completion, DateTimeOffset now, CancellationToken ct)
    {
        if (completion.Status == WorkItemStatus.Failed)
        {
            var reason = completion.Error?.Detail ?? "分配 Agent 执行失败";
            if (run is not null)
            {
                run.Status = RunStatus.Failed;
                run.FinishedAtUtc = now;
                run.ErrorJson = completion.Error is null ? null : JsonData.Write(completion.Error);
            }
            task.WaitingReason = reason;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { role = "Dispatcher", message = reason }, now);
            return new(TaskStatus.Failed, []);
        }

        var result = completion.Result.Deserialize<DispatchResult>(JsonData.Options)
            ?? throw new DomainException("invalid_dispatch_result", "Missing dispatch result.");
        if (run is not null)
        {
            run.SessionId = result.SessionId ?? run.SessionId;
            run.Status = RunStatus.Finished;
            run.FinishedAtUtc = now;
        }

        if (!string.IsNullOrWhiteSpace(result.Question))
        {
            var question = result.Question.Trim();
            task.WaitingReason = question;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.waiting_input", new { role = "Dispatcher", question }, now);
            return new(TaskStatus.WaitingInput, []);
        }

        var projectRow = await db.Projects.FindAsync([task.ProjectId], ct) ?? throw ConfigurationService.NotFound("Project");
        var project = ConfigurationService.ToDto(projectRow);
        var worker = result.SelectedAgentProfileId is { } selectedId
            ? await db.AgentProfiles.FindAsync([selectedId], ct)
            : null;
        var candidateAllowed = worker is not null && worker.Enabled && worker.Role == AgentRole.Worker &&
            (project.CandidateAgentProfileIds.Length == 0 || project.CandidateAgentProfileIds.Contains(worker.Id));
        if (!candidateAllowed)
        {
            var message = "分配结果无效：选择的实施 Agent 不存在、已禁用或不在项目候选列表中。";
            if (run is not null)
            {
                run.Status = RunStatus.Failed;
                run.ErrorJson = JsonData.Write(new ApiError("about:blank", "dispatch_invalid_candidate", 422, "dispatch_invalid_candidate", message, work.Id.ToString("N")));
            }
            task.WaitingReason = message;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { role = "Dispatcher", message }, now);
            return new(TaskStatus.Failed, []);
        }

        task.SelectedAgentProfileId = worker!.Id;
        task.WaitingReason = null;
        task.UpdatedAtUtc = now;
        var reasonText = string.IsNullOrWhiteSpace(result.Reason) ? "符合项目与需求能力要求" : result.Reason.Trim();
        AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.assigned",
            new { agentProfileId = worker.Id, agentName = worker.Name, reason = reasonText }, now);
        var nextPlan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, worker.Id, work.Generation + 1, $"after:{work.Id:N}", ct);
        return new(TaskStatus.Queued, [nextPlan]);
    }

    private static Task<WorkTransition> PlanExecuteAsync(OrchestrationDbContext db, TaskRecord task, WorkItemRecord work,
        RunRecord? run, CompleteWorkRequest completion, DateTimeOffset now, CancellationToken ct)
    {
        ExecuteResult? result = null;
        if (completion.Result.ValueKind == JsonValueKind.Object && completion.Result.TryGetProperty("outcome", out _))
            result = completion.Result.Deserialize<ExecuteResult>(JsonData.Options);

        if (run is not null)
        {
            if (result is not null)
            {
                run.SessionId = result.SessionId ?? run.SessionId;
                run.WorkspaceId = result.WorkspaceId ?? run.WorkspaceId;
                run.BaseRevision = result.BaseRevision ?? run.BaseRevision;
                run.ActiveElapsedMilliseconds = Math.Max(run.ActiveElapsedMilliseconds, result.ActiveElapsedMilliseconds);
            }
            run.FinishedAtUtc = now;
        }

        if (completion.Status == WorkItemStatus.Failed || result is null || result.Outcome == ExecuteOutcome.Failed)
        {
            var reason = completion.Error?.Detail ?? result?.Summary ?? "实施 Agent 执行失败";
            if (run is not null)
            {
                run.Status = RunStatus.Failed;
                run.ErrorJson = completion.Error is null ? null : JsonData.Write(completion.Error);
            }
            task.WaitingReason = reason;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { role = "Worker", message = reason }, now);
            return Task.FromResult(new WorkTransition(TaskStatus.Failed, []));
        }

        if (result.Outcome == ExecuteOutcome.WaitingInput)
        {
            var question = string.IsNullOrWhiteSpace(result.Question) ? (result.Summary ?? "需要补充信息") : result.Question.Trim();
            if (run is not null) run.Status = RunStatus.Waiting;
            task.WaitingReason = question;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.waiting_input", new { role = "Worker", question }, now);
            return Task.FromResult(new WorkTransition(TaskStatus.WaitingInput, []));
        }

        if (run is not null) run.Status = RunStatus.Finished;
        task.WaitingReason = null;
        task.UpdatedAtUtc = now;
        AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.execution_reported",
            new { summary = result.Summary ?? "已提交候选成果", report = result.Report }, now);
        var validatePlan = new WorkPlan(WorkItemKind.Validate, $"validate:{task.Id}:{work.Id:N}",
            JsonData.Element(new { taskId = task.Id, runId = work.RunId, requirementVersion = task.RequirementVersion, result.WorkspaceId, result.BaseRevision, result.Report }),
            TaskId: task.Id, ProjectId: task.ProjectId, RunId: work.RunId, Generation: work.Generation);
        return Task.FromResult(new WorkTransition(TaskStatus.Verifying, [validatePlan]));
    }

    internal static void AddTaskEvent(OrchestrationDbContext db, Guid taskId, Guid? runId, Guid? workItemId, string type, object payload, DateTimeOffset now) =>
        db.Events.Add(new()
        {
            SourceEventId = Guid.NewGuid(),
            TaskId = taskId,
            RunId = runId,
            WorkItemId = workItemId,
            Type = type,
            PayloadJson = JsonData.Write(payload),
            CreatedAtUtc = now
        });
}

internal static class OrchestrationWorkPlanner
{
    public static async Task<WorkPlan?> TryBuildDispatchPlanAsync(OrchestrationDbContext db, TaskRecord task, string idempotencySuffix,
        DateTimeOffset now, CancellationToken ct)
    {
        var settings = await ConfigurationService.RuntimeAsync(db, ct);
        var dispatcher = settings.DispatcherAgentProfileId is { } dispatcherId
            ? await db.AgentProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == dispatcherId && x.Enabled && x.Role == AgentRole.Dispatcher, ct)
            : null;
        if (dispatcher is null)
        {
            task.WaitingReason = "未配置有效的默认分配 Agent，请在系统配置中设置后自动调度。";
            task.UpdatedAtUtc = now;
            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, null, null, "task.dispatch_blocked", new { reason = task.WaitingReason }, now);
            return null;
        }

        var projectRow = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct);
        var project = ConfigurationService.ToDto(projectRow);
        var workers = await db.AgentProfiles.AsNoTracking()
            .Where(x => x.Enabled && x.Role == AgentRole.Worker)
            .OrderBy(x => x.Name)
            .ToListAsync(ct);
        var candidates = project.CandidateAgentProfileIds.Length > 0
            ? workers.Where(x => project.CandidateAgentProfileIds.Contains(x.Id)).Select(ConfigurationService.ToDto).ToArray()
            : workers.Select(ConfigurationService.ToDto).ToArray();
        var inputs = (await db.TaskInputs.AsNoTracking().Where(x => x.TaskId == task.Id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToInputDto).ToArray();
        var attachments = (await db.Attachments.AsNoTracking().Where(x => x.TaskId == task.Id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToAttachmentDto).ToArray();

        task.WaitingReason = null;
        var payload = JsonData.Element(new DispatchWork(TaskProjection.ToTaskDto(task), project, ConfigurationService.ToDto(dispatcher), candidates, inputs, attachments));
        return new WorkPlan(WorkItemKind.Dispatch, $"dispatch:{task.Id}:{idempotencySuffix}", payload, TaskId: task.Id, AgentProfileId: dispatcher.Id, ProjectId: project.Id);
    }

    public static async Task UnblockPendingDispatchesAsync(OrchestrationDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var blocked = await db.Tasks.Where(x => x.Status == TaskStatus.Submitted && x.SelectedAgentProfileId == null && x.WaitingReason != null).ToListAsync(ct);
        if (blocked.Count == 0) return;
        foreach (var task in blocked)
        {
            var hasActive = await db.WorkItems.AnyAsync(x => x.TaskId == task.Id && x.Kind == WorkItemKind.Dispatch &&
                (x.Status == WorkItemStatus.Pending || x.Status == WorkItemStatus.Leased || x.Status == WorkItemStatus.Running || x.Status == WorkItemStatus.Reconciling), ct);
            if (hasActive) continue;
            if (await TryBuildDispatchPlanAsync(db, task, $"unblock:{now.UtcTicks}", now, ct) is { } plan)
            {
                var row = new WorkItemRecord
                {
                    Id = Guid.NewGuid(),
                    TaskId = plan.TaskId,
                    AgentProfileId = plan.AgentProfileId,
                    ProjectId = plan.ProjectId,
                    Kind = plan.Kind,
                    Generation = 1,
                    IdempotencyKey = plan.IdempotencyKey,
                    PayloadJson = plan.Payload.GetRawText(),
                    CreatedAtUtc = now,
                    AvailableAtUtc = now,
                    Status = WorkItemStatus.Pending
                };
                db.WorkItems.Add(row);
                OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, null, row.Id, "work.queued", new { row.Kind }, now);
            }
        }
    }

    public static async Task<WorkPlan> BuildExecutePlanAsync(OrchestrationDbContext db, TaskRecord task, Guid workerId, int generation,
        string idempotencySuffix, CancellationToken ct, bool resumeWaitingRun = false)
    {
        var projectRow = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct);
        var project = ConfigurationService.ToDto(projectRow);
        var workerRow = await db.AgentProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == workerId, ct)
            ?? throw ConfigurationService.NotFound("Worker Agent");
        var worker = ConfigurationService.ToDto(workerRow);
        var pendingInputs = (await db.TaskInputs.AsNoTracking()
            .Where(x => x.TaskId == task.Id && x.DeliveryStatus == InputDeliveryStatus.Pending)
            .OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToInputDto).ToArray();
        var attachments = (await db.Attachments.AsNoTracking().Where(x => x.TaskId == task.Id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToAttachmentDto).ToArray();
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(x => x.TaskId == task.Id && x.State == "Ready" && x.OwningRunId == null && x.RepositoryReferenceJson == task.SourceBranchJson)
            .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct);
        var previousRun = await db.Runs.AsNoTracking()
            .Where(x => x.TaskId == task.Id && x.Role == AgentRole.Worker)
            .OrderByDescending(x => x.Attempt).FirstOrDefaultAsync(ct);
        var canReuseWorkspace = workspace is not null && MatchesProjectVersion(previousRun, project.Version);
        var elapsed = resumeWaitingRun && previousRun is not null ? previousRun.ActiveElapsedMilliseconds : 0L;
        var payload = JsonData.Element(new ExecuteWork(TaskProjection.ToTaskDto(task), project, worker, pendingInputs, attachments,
            resumeWaitingRun ? previousRun?.SessionId : null,
            canReuseWorkspace ? workspace!.Id : null,
            canReuseWorkspace ? workspace!.Generation : null,
            canReuseWorkspace ? workspace!.BaseRevision : null,
            elapsed,
            task.WaitingReason));
        return new WorkPlan(WorkItemKind.Execute, $"execute:{task.Id}:{idempotencySuffix}", payload,
            TaskId: task.Id, AgentProfileId: worker.Id, ProjectId: project.Id, Generation: Math.Max(1, generation));
    }

    private static bool MatchesProjectVersion(RunRecord? run, int projectVersion)
    {
        if (run is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(run.ConfigurationSnapshotJson);
            return doc.RootElement.TryGetProperty("project", out var p) && p.TryGetProperty("version", out var v) && v.GetInt32() == projectVersion;
        }
        catch { return false; }
    }
}
