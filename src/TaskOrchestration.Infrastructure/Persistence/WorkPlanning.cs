using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Artifacts;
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
    public const int MaxValidationReworkAttempts = 2;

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

        // A superseded stage may still report success, failure or cancellation. None may change the current task.
        if (work.Kind == WorkItemKind.Validate)
        {
            var validation = JsonData.Read<ValidateWork>(work.PayloadJson);
            if (validation.RequirementVersion != task.RequirementVersion || work.RunId != task.CurrentRunId)
                return new(null, []);
        }
        if (work.Kind is WorkItemKind.Execute or WorkItemKind.Dispatch && work.RunId != task.CurrentRunId)
            return new(null, []);

        if (completion.Status == WorkItemStatus.Cancelled || task.CancellationRequested)
        {
            if (run is not null) { run.Status = RunStatus.Cancelled; run.FinishedAtUtc = now; }
            task.CancellationRequested = false;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.cancelled", new { work.Kind }, now);
            return new(TaskStatus.Cancelled, []);
        }

        return work.Kind switch
        {
            WorkItemKind.Dispatch => await PlanDispatchAsync(db, task, work, run, completion, now, ct),
            WorkItemKind.Execute => await PlanExecuteAsync(db, task, work, run, completion, now, ct),
            WorkItemKind.Validate => await PlanValidateAsync(db, task, work, completion, now, ct),
            WorkItemKind.Deliver => await PlanDeliverAsync(db, task, work, completion, now, ct),
            _ => new(null, [])
        };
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

    private static async Task<WorkTransition> PlanExecuteAsync(OrchestrationDbContext db, TaskRecord task, WorkItemRecord work,
        RunRecord? run, CompleteWorkRequest completion, DateTimeOffset now, CancellationToken ct)
    {
        ExecuteResult? result = null;
        if (completion.Result.ValueKind == JsonValueKind.Object && completion.Result.TryGetProperty("outcome", out _))
            result = completion.Result.Deserialize<ExecuteResult>(JsonData.Options);
        var completedVersion = result?.RequirementVersion ?? run?.RequirementVersion ?? 0;

        if (run is not null)
        {
            if (result is not null)
            {
                run.SessionId = result.SessionId ?? run.SessionId;
                run.WorkspaceId = result.WorkspaceId ?? run.WorkspaceId;
                run.BaseRevision = result.BaseRevision ?? run.BaseRevision;
                run.ActiveElapsedMilliseconds = Math.Max(run.ActiveElapsedMilliseconds, result.ActiveElapsedMilliseconds);
                run.RequirementVersion = completedVersion;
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
            return new(TaskStatus.Failed, []);
        }

        // Inputs can arrive after the Runner's final control poll. Schedule another turn instead of relabelling its result.
        if (completedVersion != task.RequirementVersion || await db.TaskInputs.AnyAsync(x => x.TaskId == task.Id && x.DeliveryStatus == InputDeliveryStatus.Pending, ct))
        {
            if (run is not null) run.Status = RunStatus.Finished;
            var next = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, task.SelectedAgentProfileId!.Value,
                work.Generation + 1, $"new-input:{work.Id:N}", ct, resumeWaitingRun: true);
            task.WaitingReason = null;
            return new(TaskStatus.Queued, [next]);
        }

        if (result.Outcome == ExecuteOutcome.WaitingInput)
        {
            var question = string.IsNullOrWhiteSpace(result.Question) ? (result.Summary ?? "需要补充信息") : result.Question.Trim();
            if (run is not null) run.Status = RunStatus.Waiting;
            task.WaitingReason = question;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.waiting_input", new { role = "Worker", question }, now);
            return new(TaskStatus.WaitingInput, []);
        }

        if (run is not null) run.Status = RunStatus.Finished;
        task.WaitingReason = null;
        task.UpdatedAtUtc = now;
        AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.execution_reported",
            new { summary = result.Summary ?? "已提交候选成果", report = result.Report, artifactId = result.ArtifactId }, now);

        var projectRow = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct);
        var project = ConfigurationService.ToDto(projectRow);
        if (result.ArtifactId is not { } artifactId || !await db.Artifacts.AnyAsync(a => a.Id == artifactId && a.TaskId == task.Id &&
            a.RunId == work.RunId && a.Kind == ArtifactKind.ChangeSet && a.RequirementVersion == completedVersion, ct))
        {
            task.WaitingReason = "执行成果与本轮需求版本不一致，已阻止验证和交付。";
            return new(TaskStatus.Failed, []);
        }
        var reworkAttempt = await db.WorkItems.CountAsync(x => x.TaskId == task.Id && x.Kind == WorkItemKind.Validate && x.Status == WorkItemStatus.Succeeded, ct);
        var validatePayload = new ValidateWork(task.Id, project, JsonData.Read<BranchReference>(task.SourceBranchJson),
            completedVersion, result.ArtifactId, result.WorkspaceGeneration ?? work.Generation,
            result.BaseRevision ?? run?.BaseRevision ?? "", reworkAttempt);
        var validatePlan = new WorkPlan(WorkItemKind.Validate, $"validate:{task.Id}:{work.Id:N}",
            JsonData.Element(validatePayload), TaskId: task.Id, ProjectId: task.ProjectId, RunId: work.RunId,
            Generation: result.WorkspaceGeneration ?? work.Generation);
        return new(TaskStatus.Verifying, [validatePlan]);
    }

    private static async Task<WorkTransition> PlanValidateAsync(OrchestrationDbContext db, TaskRecord task, WorkItemRecord work,
        CompleteWorkRequest completion, DateTimeOffset now, CancellationToken ct)
    {
        if (completion.Status == WorkItemStatus.Failed)
        {
            var reason = completion.Error?.Detail ?? "验证阶段执行异常";
            task.WaitingReason = reason;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { role = "Validation", message = reason }, now);
            return new(TaskStatus.Failed, []);
        }

        var valWork = JsonData.Read<ValidateWork>(work.PayloadJson);
        var val = completion.Result.Deserialize<ValidateResult>(JsonData.Options)
            ?? throw new DomainException("invalid_validation_result", "Missing validation result.");

        if (val.RequirementVersion != task.RequirementVersion || val.RequirementVersion != valWork.RequirementVersion ||
            val.ArtifactId != valWork.ArtifactId)
        {
            task.WaitingReason = "验证回执与领取的需求或成果不一致，已阻止交付。";
            return new(TaskStatus.Failed, []);
        }

        if (val.ArtifactId is not { } validatedArtifact || !await db.Artifacts.AnyAsync(a => a.Id == validatedArtifact &&
            a.TaskId == task.Id && a.RunId == work.RunId && a.Kind == ArtifactKind.ChangeSet && a.RequirementVersion == val.RequirementVersion, ct))
        {
            task.WaitingReason = "验证关联的成果不存在或需求版本不一致，已阻止交付。";
            return new(TaskStatus.Failed, []);
        }

        if (!val.Configured)
        {
            task.DeliveryStatus = DeliveryStatus.Pending;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.validated",
                new { configured = false, passed = false, summary = val.Summary, artifactId = val.ArtifactId }, now);
            return new(TaskStatus.Ready, []);
        }

        if (val.Passed)
        {
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.validated",
                new { configured = true, passed = true, summary = val.Summary, artifactId = val.ArtifactId }, now);

            var project = ConfigurationService.ToDto(await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct));
            if (project.DeliverySettings.Mode == DeliveryMode.Automatic && val.ArtifactId is { } aid)
            {
                task.DeliveryStatus = DeliveryStatus.InProgress;
                var deliverPlan = OrchestrationWorkPlanner.BuildDeliverPlan(task, project, aid, valWork.WorkspaceGeneration,
                    valWork.BaseRevision, inspectOnly: false, completionSummary: null);
                return new(TaskStatus.Delivering, [deliverPlan]);
            }

            task.DeliveryStatus = DeliveryStatus.Pending;
            return new(TaskStatus.Ready, []);
        }

        if (valWork.ReworkAttempt < MaxValidationReworkAttempts && task.SelectedAgentProfileId is { } workerId)
        {
            var failedCmd = val.Commands.LastOrDefault();
            var feedback = failedCmd is null
                ? val.Summary
                : $"自动验证失败，请修复后重新验证：\n命令：{failedCmd.Executable} {string.Join(' ', failedCmd.Arguments)}\n退出码：{failedCmd.ExitCode}\n输出：\n{Truncate(failedCmd.Output, 3000)}";
            var reworkInput = new TaskInputRecord
            {
                Id = Guid.NewGuid(),
                TaskId = task.Id,
                OperationId = Guid.NewGuid(),
                Kind = TaskInputKind.Rework,
                Content = feedback,
                RequirementVersion = task.RequirementVersion,
                DeliveryStatus = InputDeliveryStatus.Pending,
                CreatedAtUtc = now
            };
            db.TaskInputs.Add(reworkInput);
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.validation_rework",
                new { attempt = valWork.ReworkAttempt + 1, maxAttempts = MaxValidationReworkAttempts, summary = val.Summary }, now);

            var maxGen = await db.WorkItems.Where(x => x.TaskId == task.Id).Select(x => (int?)x.Generation).MaxAsync(ct) ?? valWork.WorkspaceGeneration;
            var executePlan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, workerId, maxGen + 1, $"rework:{work.Id:N}", ct);
            return new(TaskStatus.Queued, [executePlan]);
        }

        task.WaitingReason = $"自动验证失败且已达到最大返工次数（{MaxValidationReworkAttempts} 次）：{val.Summary}";
        task.UpdatedAtUtc = now;
        AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.failed", new { role = "Validation", message = task.WaitingReason }, now);
        return new(TaskStatus.Failed, []);
    }

    private static Task<WorkTransition> PlanDeliverAsync(OrchestrationDbContext db, TaskRecord task, WorkItemRecord work,
        CompleteWorkRequest completion, DateTimeOffset now, CancellationToken ct)
    {
        if (completion.Status == WorkItemStatus.Failed)
        {
            task.DeliveryStatus = DeliveryStatus.Failed;
            task.WaitingReason = completion.Error?.Detail ?? "仓库交付失败";
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.delivery_failed", new { message = task.WaitingReason }, now);
            return Task.FromResult(new WorkTransition(TaskStatus.Ready, []));
        }

        var result = completion.Result.Deserialize<DeliverResult>(JsonData.Options)
            ?? throw new DomainException("invalid_delivery_result", "Missing delivery result.");

        if (result.Outcome == DeliveryOutcome.Succeeded)
        {
            task.DeliveryStatus = DeliveryStatus.Succeeded;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.delivered",
                new { target = result.Target, revision = result.Revision, branch = result.Branch, commitMessage = result.CommitMessage, artifactId = result.DeliveryArtifactId }, now);
            return Task.FromResult(new WorkTransition(TaskStatus.Completed, []));
        }

        if (result.Outcome == DeliveryOutcome.Uncertain)
        {
            task.DeliveryStatus = DeliveryStatus.Uncertain;
            task.WaitingReason = result.ErrorMessage ?? "交付结果未知，等待核实远端仓库";
            task.UpdatedAtUtc = now;
            AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.delivery_uncertain",
                new { target = result.Target, message = task.WaitingReason }, now);
            return Task.FromResult(new WorkTransition(TaskStatus.Delivering, []));
        }

        task.DeliveryStatus = DeliveryStatus.Failed;
        task.WaitingReason = result.ErrorMessage ?? "仓库交付发生冲突或失败";
        task.UpdatedAtUtc = now;
        AddTaskEvent(db, task.Id, work.RunId, work.Id, "task.delivery_failed",
            new { code = result.ErrorCode, target = result.Target, message = task.WaitingReason }, now);
        return Task.FromResult(new WorkTransition(TaskStatus.Ready, []));
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "\n…（输出已截断）";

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
        var inputs = (await InputsAsync(db, task.Id, ct))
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
        var allInputs = await InputsAsync(db, task.Id, ct);
        var pendingInputs = allInputs.Where(x => x.DeliveryStatus == InputDeliveryStatus.Pending)
            .Select(TaskProjection.ToInputDto).ToArray();
        var uncertainInputs = allInputs.Where(x => x.DeliveryStatus is InputDeliveryStatus.Sent or InputDeliveryStatus.Uncertain)
            .Select(x => $"输入 {x.Id}（需求 v{x.RequirementVersion}，{x.CreatedAtUtc:O}）：{x.Content}").ToArray();
        var attachments = (await db.Attachments.AsNoTracking().Where(x => x.TaskId == task.Id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToAttachmentDto).ToArray();
        // Completion can release ownership and update the previous run in this same transaction.
        var workspaces = await db.Workspaces
            .Where(x => x.TaskId == task.Id)
            .OrderByDescending(x => x.Generation).ToListAsync(ct);
        if (workspaces.Any(x => x.CleanupStatus == WorkspaceCleanupStatus.PendingCleanup))
            throw new DomainException("workspace_cleanup_in_progress", "工作区正在核验或清理，请稍后重试；已有修改仍在保全检查中。", 409);
        var maxWsGen = workspaces.Select(x => (int?)x.Generation).Max() ?? 0;
        var hasUnconfirmedOwner = workspaces.Any(x => x.OwningRunId != null);
        var workspace = workspaces.FirstOrDefault(x =>
            x.State == "Ready" && x.OwningRunId == null && x.CleanupStatus is WorkspaceCleanupStatus.Active or WorkspaceCleanupStatus.Skipped &&
            x.RepositoryReferenceJson == task.SourceBranchJson && Directory.Exists(x.Path));
        var previousRun = await db.Runs
            .Where(x => x.TaskId == task.Id && x.Role == AgentRole.Worker)
            .OrderByDescending(x => x.Attempt).FirstOrDefaultAsync(ct);
        var canReuseWorkspace = workspace is not null && MatchesProjectVersion(previousRun, project.Version);
        Guid? restoreFromArtifactId = null;
        string? restoreBaseRevision = null;
        var effectiveGeneration = Math.Max(1, generation);
        if (!canReuseWorkspace)
        {
            effectiveGeneration = Math.Max(effectiveGeneration, maxWsGen + 1);
            var latestChangeSet = await db.Artifacts.AsNoTracking()
                .Where(x => x.TaskId == task.Id && x.Kind == ArtifactKind.ChangeSet)
                .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
            if (latestChangeSet is not null && File.Exists(latestChangeSet.Path))
            {
                restoreFromArtifactId = latestChangeSet.Id;
                var manifest = await ArtifactPackage.ReadManifestAsync(latestChangeSet.Path, ct);
                if (manifest.TaskId != task.Id || manifest.RunId != latestChangeSet.RunId || string.IsNullOrWhiteSpace(manifest.BaseRevision))
                    throw new DomainException("artifact_restore_invalid", "成果恢复清单与任务不匹配，已保留原工作区。");
                restoreBaseRevision = manifest.BaseRevision;
            }
            else if (workspaces.Any(x => x.CleanupStatus == WorkspaceCleanupStatus.Cleaned || x.State == "RecoveryRequired"))
                throw new DomainException("artifact_restore_missing", "原工作区已清理或来自中断快照，缺少完整成果，无法自动重建。请检查保留的恢复材料。", 409);
        }
        var sameReqRecovery = previousRun is not null && previousRun.RequirementVersion == task.RequirementVersion &&
            previousRun.Status is RunStatus.Interrupted or RunStatus.Cancelling;
        var elapsed = (resumeWaitingRun || sameReqRecovery) && previousRun is not null ? previousRun.ActiveElapsedMilliseconds : 0L;
        var handoff = task.WaitingReason;
        if (hasUnconfirmedOwner)
            handoff = string.IsNullOrWhiteSpace(handoff)
                ? "前次运行退出状态尚未完全确认，已安全隔离至新工作区代次继续执行。"
                : $"{handoff}\n（注意：前次运行退出状态未确认，已隔离至新工作区代次。）";
        var payload = JsonData.Element(new ExecuteWork(TaskProjection.ToTaskDto(task), project, worker, pendingInputs, attachments,
            resumeWaitingRun || sameReqRecovery ? previousRun?.SessionId : null,
            canReuseWorkspace ? workspace!.Id : null,
            canReuseWorkspace ? workspace!.Generation : null,
            canReuseWorkspace ? workspace!.BaseRevision : restoreBaseRevision,
            elapsed,
            handoff,
            restoreFromArtifactId,
            uncertainInputs.Length > 0 ? uncertainInputs : null,
            allInputs.Where(x => x.DeliveryStatus is InputDeliveryStatus.Sent or InputDeliveryStatus.Uncertain).Select(TaskProjection.ToInputDto).ToArray()));
        return new WorkPlan(WorkItemKind.Execute, $"execute:{task.Id}:{idempotencySuffix}", payload,
            TaskId: task.Id, AgentProfileId: worker.Id, ProjectId: project.Id, Generation: effectiveGeneration);
    }

    private static async Task<TaskInputRecord[]> InputsAsync(OrchestrationDbContext db, Guid taskId, CancellationToken ct)
    {
        var persisted = await db.TaskInputs.Where(x => x.TaskId == taskId).ToListAsync(ct);
        // Include inputs added in this transaction before SaveChanges (clarification, continuation and validation rework).
        return persisted.Concat(db.TaskInputs.Local.Where(x => x.TaskId == taskId)).DistinctBy(x => x.Id)
            .OrderBy(x => x.CreatedAtUtc).ToArray();
    }

    public static WorkPlan BuildDeliverPlan(TaskRecord task, ProjectDto project, Guid artifactId, int workspaceGeneration,
        string baseRevision, bool inspectOnly, string? completionSummary)
    {
        var branch = JsonData.Read<BranchReference>(task.SourceBranchJson);
        var target = !string.IsNullOrWhiteSpace(project.DeliverySettings.Target)
            ? project.DeliverySettings.Target!.Trim()
            : project.RepositoryType == RepositoryType.Svn
                ? branch.Key
                : $"task/{task.Id:N}/g{workspaceGeneration}";
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{task.Id:N}:{artifactId:N}:{target}"));
        var deliveryKey = Convert.ToHexString(keyBytes)[..12].ToLowerInvariant();
        var deliverPayload = new DeliverWork(TaskProjection.ToTaskDto(task), project, artifactId, task.RequirementVersion,
            deliveryKey, target, workspaceGeneration, baseRevision, inspectOnly, completionSummary);
        var idempotencyKey = inspectOnly
            ? $"deliver-inspect:{task.Id}:{artifactId:N}:{DateTimeOffset.UtcNow.UtcTicks}"
            : $"deliver:{task.Id}:{artifactId:N}:{deliveryKey}:{Guid.NewGuid():N}";
        return new WorkPlan(WorkItemKind.Deliver, idempotencyKey, JsonData.Element(deliverPayload),
            TaskId: task.Id, ProjectId: task.ProjectId, RunId: task.CurrentRunId, Generation: workspaceGeneration);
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
