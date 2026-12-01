using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class TaskService(DatabaseStore store, WorkQueue queue, TimeProvider clock, ITaskEventNotifier? notifier = null, ArtifactService? artifacts = null)
{
    private DateTimeOffset Now => clock.GetUtcNow();

    private async Task NotifySafeAsync(TaskNotificationBatch batch)
    {
        if (notifier is null || (batch.Events.Length == 0 && batch.UpdatedTasks.Length == 0)) return;
        try { await notifier.PublishAsync(batch, CancellationToken.None); } catch { }
    }

    public static TaskValidationLimitsDto GetLimits() => new(
        TaskLimits.TitleMaxLength,
        TaskLimits.DescriptionMaxLength,
        TaskLimits.AcceptanceCriteriaMaxLength,
        TaskLimits.InputMaxLength,
        TaskLimits.AttachmentMaxBytes.ToString(CultureInfo.InvariantCulture));

    public async Task<TaskDto> CreateAsync(CreateTaskRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            const string scope = "task:create";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var title = (request.Title ?? "").Trim();
            var description = (request.Description ?? "").Trim();
            var criteria = (request.AcceptanceCriteria ?? "").Trim();
            ConfigurationService.Require(title.Length is > 0 and <= TaskLimits.TitleMaxLength, $"任务标题必填且不超过 {TaskLimits.TitleMaxLength} 字。");
            ConfigurationService.Require(description.Length is > 0 and <= TaskLimits.DescriptionMaxLength, $"需求描述必填且不超过 {TaskLimits.DescriptionMaxLength} 字。");
            ConfigurationService.Require(criteria.Length is > 0 and <= TaskLimits.AcceptanceCriteriaMaxLength, $"验收条件必填且不超过 {TaskLimits.AcceptanceCriteriaMaxLength} 字。");

            var projectRow = await db.Projects.FindAsync([request.ProjectId], ct) ?? throw ConfigurationService.NotFound("Project");
            var project = ConfigurationService.ToDto(projectRow);
            ConfigurationService.Require(request.SourceBranch is not null &&
                request.SourceBranch.RepositoryType == project.RepositoryType &&
                !string.IsNullOrWhiteSpace(request.SourceBranch.Key) &&
                !string.IsNullOrWhiteSpace(request.SourceBranch.DisplayName) &&
                !string.IsNullOrWhiteSpace(request.SourceBranch.Location), "请选择有效的项目分支。");

            var cache = projectRow.BranchCacheJson is null ? null : JsonData.Read<BranchListDto>(projectRow.BranchCacheJson);
            if (cache is null || cache.ProjectVersion != project.Version)
                throw new DomainException("branch_cache_stale", "项目分支列表尚未加载或已过期，请先刷新分支。", 409);

            var branchValid = cache.Branches.Any(b =>
                b.RepositoryType == request.SourceBranch!.RepositoryType &&
                b.Key == request.SourceBranch.Key &&
                b.Location == request.SourceBranch.Location);
            ConfigurationService.Require(branchValid, "所选分支不属于该项目当前配置，请刷新分支后重试。");

            var attachmentIds = (request.AttachmentIds ?? []).Distinct().ToArray();
            var attachments = attachmentIds.Length == 0
                ? []
                : await db.Attachments.Where(x => attachmentIds.Contains(x.Id)).ToListAsync(ct);
            ConfigurationService.Require(attachments.Count == attachmentIds.Length && attachments.All(x => x.TaskId is null),
                "存在无效或已被其他任务占用的附件。");

            var now = Now;
            var displayNumber = await WorkQueue.AllocateTaskNumberAsync(db, ct);
            var task = new TaskRecord
            {
                Id = Guid.NewGuid(),
                DisplayNumber = displayNumber,
                ProjectId = project.Id,
                Title = title,
                Description = description,
                AcceptanceCriteria = criteria,
                SourceBranchJson = JsonData.Write(request.SourceBranch),
                RequirementVersion = 1,
                Status = TaskStatus.Submitted,
                DeliveryStatus = DeliveryStatus.None,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.Tasks.Add(task);
            foreach (var attachment in attachments) attachment.TaskId = task.Id;
            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, null, null, "task.submitted",
                new { displayNumber, title, branch = request.SourceBranch!.Key, attachmentCount = attachments.Count }, now);

            if (await OrchestrationWorkPlanner.TryBuildDispatchPlanAsync(db, task, $"create:{task.RequirementVersion}", now, ct) is { } plan)
                queue.AddWork(db, plan);

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<PageResponse<TaskCardDto>> ListAsync(string? search, Guid? projectId, RepositoryType? repositoryType,
        TaskStatus? status, int page = 1, int pageSize = 30, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        await using var db = store.CreateContext();
        var query = await BuildFilteredQueryAsync(db, search, projectId, repositoryType, status, ct);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.UpdatedAtUtc).ThenByDescending(x => x.CreatedAtUtc)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var cards = await TaskProjection.BuildCardsAsync(db, rows, ct);
        return new(cards, page, pageSize, total);
    }

    public async Task<TaskBoardDto> GetBoardAsync(string? search, Guid? projectId, RepositoryType? repositoryType,
        TaskStatus? status, int columnLimit = 50, CancellationToken ct = default)
    {
        columnLimit = Math.Clamp(columnLimit, 1, 200);
        await using var db = store.CreateContext();
        var baseQuery = await BuildFilteredQueryAsync(db, search, projectId, repositoryType, null, ct);
        var failedCount = await baseQuery.CountAsync(x => x.Status == TaskStatus.Failed, ct);
        var cancelledCount = await baseQuery.CountAsync(x => x.Status == TaskStatus.Cancelled, ct);

        var filteredQuery = status is { } targetStatus ? baseQuery.Where(x => x.Status == targetStatus) : baseQuery;
        var allRows = await filteredQuery.OrderByDescending(x => x.UpdatedAtUtc).ThenByDescending(x => x.CreatedAtUtc).ToListAsync(ct);
        var cards = await TaskProjection.BuildCardsAsync(db, allRows, ct);
        var cardMap = cards.ToDictionary(x => x.Id);

        var columns = Enum.GetValues<BoardColumn>().Select(col =>
        {
            var matching = allRows.Where(x => TaskPresentation.GetColumn(x.Status) == col).ToList();
            var items = matching.Take(columnLimit).Select(x => cardMap[x.Id]).ToArray();
            var nextCursor = matching.Count > columnLimit ? matching[columnLimit - 1].UpdatedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture) : null;
            return new BoardColumnDto(col, matching.Count, items, nextCursor);
        }).ToArray();

        return new(columns, failedCount, cancelledCount);
    }

    public async Task<TaskDetailDto> GetDetailAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw ConfigurationService.NotFound("Task");
        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct);
        var agentName = task.SelectedAgentProfileId is { } aid
            ? await db.AgentProfiles.AsNoTracking().Where(x => x.Id == aid).Select(x => x.Name).SingleOrDefaultAsync(ct)
            : null;
        var attachments = (await db.Attachments.AsNoTracking().Where(x => x.TaskId == id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToAttachmentDto).ToArray();
        var inputs = (await db.TaskInputs.AsNoTracking().Where(x => x.TaskId == id).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct))
            .Select(TaskProjection.ToInputDto).ToArray();
        var maxEventId = await db.Events.AsNoTracking().Where(x => x.TaskId == id).Select(x => (long?)x.EventId).MaxAsync(ct);
        var artifact = await db.Artifacts.AsNoTracking().Where(x => x.TaskId == id && x.Kind == ArtifactKind.ChangeSet)
            .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);

        string? validationSummary = null;
        if (artifacts is not null)
        {
            var val = await artifacts.GetValidationAsync(id, artifact?.Id, ct);
            validationSummary = val.Message;
        }

        DeliveryRecordDto? delivery = null;
        var projectConfig = ConfigurationService.ToDto(project);
        var completedDelivery = await db.WorkItems.AsNoTracking().Where(x => x.TaskId == id && x.Kind == WorkItemKind.Deliver &&
            x.Status == WorkItemStatus.Succeeded && x.ResultJson != null).OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (completedDelivery is not null)
        {
            var payload = JsonData.Read<DeliverWork>(completedDelivery.PayloadJson);
            var result = JsonData.Read<DeliverResult>(completedDelivery.ResultJson!);
            if (payload.RequirementVersion == task.RequirementVersion)
                delivery = new(payload.ArtifactId, result.Target, payload.Project.DeliverySettings.Mode, task.DeliveryStatus,
                    result.Revision, result.Branch, result.CommitMessage, result.ErrorMessage ?? task.WaitingReason, completedDelivery.CreatedAtUtc);
        }
        var deliveryArtifact = await db.Artifacts.AsNoTracking().Where(x => x.TaskId == id && x.Kind == ArtifactKind.Delivery)
            .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (delivery is null && deliveryArtifact is not null && deliveryArtifact.RequirementVersion == task.RequirementVersion && File.Exists(deliveryArtifact.Path))
        {
            var dr = JsonData.Read<DeliverResult>(await File.ReadAllTextAsync(deliveryArtifact.Path, ct));
            delivery = new(artifact?.Id ?? deliveryArtifact.Id, dr.Target, projectConfig.DeliverySettings.Mode,
                task.DeliveryStatus, dr.Revision, dr.Branch, dr.CommitMessage, dr.ErrorMessage ?? task.WaitingReason, deliveryArtifact.CreatedAtUtc);
        }
        else if (delivery is null && artifact is not null)
        {
            var target = !string.IsNullOrWhiteSpace(projectConfig.DeliverySettings.Target)
                ? projectConfig.DeliverySettings.Target!.Trim()
                : project.RepositoryType == RepositoryType.Svn
                    ? JsonData.Read<BranchReference>(task.SourceBranchJson).Key
                    : $"task/{task.Id:N}";
            delivery = new(artifact.Id, target, projectConfig.DeliverySettings.Mode,
                task.DeliveryStatus, null, null, null, task.DeliveryStatus == DeliveryStatus.Failed || task.DeliveryStatus == DeliveryStatus.Uncertain ? task.WaitingReason : null, null);
        }

        return new(TaskProjection.ToTaskDto(task), project.Name, project.RepositoryType, agentName,
            TaskProjection.DisplayStage(task), attachments, inputs,
            maxEventId?.ToString(CultureInfo.InvariantCulture), artifact?.Id, validationSummary, delivery);
    }

    public async Task<EventPage> GetEventsAsync(Guid id, string? after = null, int limit = 200, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        long cursor = 0;
        if (!string.IsNullOrWhiteSpace(after))
            ConfigurationService.Require(long.TryParse(after, NumberStyles.Integer, CultureInfo.InvariantCulture, out cursor) && cursor >= 0, "Invalid event cursor.");
        await using var db = store.CreateContext();
        if (!await db.Tasks.AnyAsync(x => x.Id == id, ct)) throw ConfigurationService.NotFound("Task");
        var rows = await db.Events.AsNoTracking().Where(x => x.TaskId == id && x.EventId > cursor)
            .OrderBy(x => x.EventId).Take(limit + 1).ToListAsync(ct);
        var hasMore = rows.Count > limit;
        var slice = hasMore ? rows.Take(limit).ToList() : rows;
        var dtos = slice.Select(TaskProjection.ToEventDto).ToArray();
        var nextCursor = dtos.Length > 0 ? dtos[^1].EventId : after;
        return new(dtos, nextCursor, hasMore);
    }

    public async Task<RunDto[]> GetRunsAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        if (!await db.Tasks.AnyAsync(x => x.Id == id, ct)) throw ConfigurationService.NotFound("Task");
        var runs = await db.Runs.AsNoTracking().Where(x => x.TaskId == id).OrderByDescending(x => x.Attempt).ToListAsync(ct);
        var workspaceIds = runs.Where(x => x.WorkspaceId.HasValue).Select(x => x.WorkspaceId!.Value).Distinct().ToArray();
        var workspaces = workspaceIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Workspaces.AsNoTracking().Where(x => workspaceIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Path, ct);
        return runs.Select(r => new RunDto(r.Id, r.TaskId, r.Role, r.Attempt, r.AgentProfileId, r.RunnerId,
            r.SessionId, r.WorkspaceId, r.WorkspaceId is { } wid ? workspaces.GetValueOrDefault(wid) : null,
            r.BaseRevision, r.RequirementVersion, JsonData.Read<JsonElement>(r.ConfigurationSnapshotJson),
            r.Status, r.StartedAtUtc, r.FinishedAtUtc, r.LastHeartbeatAtUtc, r.ActiveElapsedMilliseconds,
            r.LastAcknowledgedInputId, r.ErrorJson is null ? null : JsonData.Read<ApiError>(r.ErrorJson))).ToArray();
    }

    public async Task<ArtifactDto[]> GetArtifactsAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        if (!await db.Tasks.AnyAsync(x => x.Id == id, ct)) throw ConfigurationService.NotFound("Task");
        var rows = await db.Artifacts.AsNoTracking().Where(x => x.TaskId == id).OrderByDescending(x => x.CreatedAtUtc).ToListAsync(ct);
        return rows.Select(a => new ArtifactDto(a.Id, a.TaskId, a.RunId, a.Kind, a.RequirementVersion, a.Revision, a.Name,
            a.ContentType, a.LengthBytes.ToString(CultureInfo.InvariantCulture), a.Sha256, a.CreatedAtUtc)).ToArray();
    }

    public async Task<TaskChangesDto> GetChangesAsync(Guid id, Guid? artifactId = null, CancellationToken ct = default)
    {
        if (artifacts is not null) return await artifacts.GetChangesAsync(id, artifactId, ct);
        await using var db = store.CreateContext();
        if (!await db.Tasks.AnyAsync(x => x.Id == id, ct)) throw ConfigurationService.NotFound("Task");
        return new(id, artifactId, 0, null, [], 0, 0, "尚未收集到代码变更成果。");
    }

    public async Task<TaskValidationDto> GetValidationAsync(Guid id, Guid? artifactId = null, CancellationToken ct = default)
    {
        if (artifacts is not null) return await artifacts.GetValidationAsync(id, artifactId, ct);
        await using var db = store.CreateContext();
        var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw ConfigurationService.NotFound("Task");
        var project = ConfigurationService.ToDto(await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct));
        var configured = project.ValidationCommands.Length > 0;
        return new(id, artifactId, task.RequirementVersion, configured, false, configured ? "Pending" : "NotConfigured", [],
            configured ? ["等待自动验证执行。"] : ["项目未配置自动验证命令。"],
            configured ? "等待自动验证执行。" : "项目未配置自动验证命令。");
    }

    public async Task<TaskDto> DeliverAsync(Guid id, DeliverTaskRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:deliver:{id}";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            var allowed = TaskPresentation.AllowedActions(task.Status, task.CancellationRequested, task.DeliveryStatus);
            ConfigurationService.Require(allowed.Contains(TaskAction.Deliver), "当前任务状态不允许发起交付。");
            if (request.RequirementVersion != task.RequirementVersion)
                throw new DomainException("requirement_version_mismatch", "需求已更新，请等待基于最新需求验证通过后再交付。", 409);

            var latestArtifact = await db.Artifacts.AsNoTracking()
                .Where(x => x.TaskId == id && x.Kind == ArtifactKind.ChangeSet)
                .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct)
                ?? throw new DomainException("artifact_not_found", "尚未生成可交付的变更成果。");
            if (latestArtifact.Id != request.ArtifactId || latestArtifact.RequirementVersion != task.RequirementVersion)
                throw new DomainException("artifact_stale", "当前选择的成果已过期，不能用于交付。", 409);

            var validationArtifact = await db.Artifacts.AsNoTracking()
                .Where(x => x.TaskId == id && x.Kind == ArtifactKind.Validation)
                .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
            ValidateResult? valResult = null;
            if (validationArtifact is not null && File.Exists(validationArtifact.Path))
                valResult = JsonData.Read<ValidateResult>(await File.ReadAllTextAsync(validationArtifact.Path, ct));

            if (valResult is null || valResult.ArtifactId != latestArtifact.Id || valResult.RequirementVersion != task.RequirementVersion)
                throw new DomainException("validation_missing", "当前成果尚未完成对应需求版本的验证。");
            if (valResult.Configured && !valResult.Passed)
                throw new DomainException("validation_failed", "自动验证未通过，不能交付。");
            if (!valResult.Configured && !request.ConfirmUnverifiedCriteria)
                throw new DomainException("unverified_criteria_confirmation_required", "项目未配置自动验证命令，请先确认验收条件后再交付。");

            var project = ConfigurationService.ToDto(await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct));
            var workspace = await db.Workspaces.AsNoTracking()
                .Where(x => x.TaskId == id && x.State == "Ready")
                .OrderByDescending(x => x.Generation).FirstOrDefaultAsync(ct)
                ?? throw new DomainException("workspace_missing", "未找到可用于交付的已准备工作区。");
            var execReport = await db.Events.AsNoTracking()
                .Where(x => x.TaskId == id && x.Type == "task.execution_reported")
                .OrderByDescending(x => x.EventId).FirstOrDefaultAsync(ct);
            string? summary = null;
            if (execReport is not null)
            {
                try { summary = JsonData.Read<JsonElement>(execReport.PayloadJson).GetProperty("summary").GetString(); } catch { }
            }

            var now = Now;
            task.Status = TaskStatus.Delivering;
            task.DeliveryStatus = DeliveryStatus.InProgress;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;

            var plan = OrchestrationWorkPlanner.BuildDeliverPlan(task, project, latestArtifact.Id, workspace.Generation,
                workspace.BaseRevision, inspectOnly: false, completionSummary: summary);
            if (!await db.WorkItems.AnyAsync(x => x.IdempotencyKey == plan.IdempotencyKey, ct))
                queue.AddWork(db, plan);

            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.delivery_requested",
                new { artifactId = latestArtifact.Id, requirementVersion = task.RequirementVersion }, now);

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<TaskDto> VerifyDeliveryAsync(Guid id, TaskMutationRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:deliver-verify:{id}";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            ConfigurationService.Require(task.DeliveryStatus == DeliveryStatus.Uncertain, "当前任务没有待核实的交付记录。");

            var previousDelivery = await db.WorkItems.AsNoTracking().Where(x => x.TaskId == id && x.Kind == WorkItemKind.Deliver)
                .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct)
                ?? throw new DomainException("delivery_missing", "未找到需要核实的交付操作。");
            var original = JsonData.Read<DeliverWork>(previousDelivery.PayloadJson);

            var now = Now;
            task.UpdatedAtUtc = now;
            var plan = new WorkPlan(WorkItemKind.Deliver, $"deliver-inspect:{id}:{request.OperationId}",
                JsonData.Element(original with { Task = TaskProjection.ToTaskDto(task), InspectOnly = true }),
                TaskId: id, ProjectId: task.ProjectId, RunId: previousDelivery.RunId, Generation: original.WorkspaceGeneration);
            queue.AddWork(db, plan);
            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.delivery_verify_requested",
                new { artifactId = original.ArtifactId }, now);

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<TaskDto> ContinueAsync(Guid id, ContinueTaskRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:continue:{id}";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            var allowed = TaskPresentation.AllowedActions(task.Status, task.CancellationRequested, task.DeliveryStatus);
            ConfigurationService.Require(allowed.Contains(TaskAction.Continue) || task.Status == TaskStatus.Ready, "当前任务状态不允许发起继续修改。");
            if (request.RequirementVersion != task.RequirementVersion)
                throw new DomainException("requirement_version_mismatch", "任务需求已变更，请刷新后重试。", 409);

            var instructions = (request.Instructions ?? "").Trim();
            ConfigurationService.Require(instructions.Length is > 0 and <= TaskLimits.InputMaxLength, $"修改说明必填且不超过 {TaskLimits.InputMaxLength} 字。");

            var now = Now;
            task.RequirementVersion++;
            task.DeliveryStatus = DeliveryStatus.None;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;

            var input = new TaskInputRecord
            {
                Id = Guid.NewGuid(),
                TaskId = task.Id,
                OperationId = request.OperationId,
                Kind = TaskInputKind.Continue,
                Content = instructions,
                RequirementVersion = task.RequirementVersion,
                DeliveryStatus = InputDeliveryStatus.Pending,
                CreatedAtUtc = now
            };
            db.TaskInputs.Add(input);
            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.input_added",
                new { inputId = input.Id, kind = input.Kind, content = input.Content, requirementVersion = task.RequirementVersion }, now);

            var pendingValidate = await db.WorkItems.Where(x => x.TaskId == task.Id && x.Kind == WorkItemKind.Validate && x.Status == WorkItemStatus.Pending).ToListAsync(ct);
            foreach (var v in pendingValidate) { v.Status = WorkItemStatus.Cancelled; v.ProcessExitConfirmed = true; }

            if (task.SelectedAgentProfileId is { } workerId)
            {
                var maxGen = await db.WorkItems.Where(x => x.TaskId == task.Id).Select(x => (int?)x.Generation).MaxAsync(ct) ?? 1;
                var plan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, workerId, maxGen + 1, $"continue:{input.Id:N}", ct);
                task.Status = TaskStatus.Queued;
                queue.AddWork(db, plan);
            }

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<TaskInputDto> AddInputAsync(Guid id, TaskInputRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:input:{id}";
            if (await Receipts.FindAsync<TaskInputDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            var allowed = TaskPresentation.AllowedActions(task.Status, task.CancellationRequested, task.DeliveryStatus);
            var requiredAction = request.Kind == TaskInputKind.Continue ? TaskAction.Continue : TaskAction.AddInput;
            ConfigurationService.Require(allowed.Contains(requiredAction), "当前任务状态不允许此输入操作。");

            var content = (request.Content ?? "").Trim();
            ConfigurationService.Require(content.Length is > 0 and <= TaskLimits.InputMaxLength, $"输入内容必填且不超过 {TaskLimits.InputMaxLength} 字。");

            var attachmentIds = (request.AttachmentIds ?? []).Distinct().ToArray();
            var attachments = attachmentIds.Length == 0 ? [] : await db.Attachments.Where(x => attachmentIds.Contains(x.Id)).ToListAsync(ct);
            ConfigurationService.Require(attachments.Count == attachmentIds.Length && attachments.All(x => x.TaskId is null), "存在无效或已被占用的附件。");
            foreach (var attachment in attachments) attachment.TaskId = task.Id;

            var now = Now;
            if (request.Kind is TaskInputKind.Supplement or TaskInputKind.Rework or TaskInputKind.Continue)
                task.RequirementVersion++;

            var input = new TaskInputRecord
            {
                Id = Guid.NewGuid(),
                TaskId = task.Id,
                OperationId = request.OperationId,
                Kind = request.Kind,
                Content = content,
                RequirementVersion = task.RequirementVersion,
                DeliveryStatus = InputDeliveryStatus.Pending,
                CreatedAtUtc = now
            };
            db.TaskInputs.Add(input);
            task.UpdatedAtUtc = now;

            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.input_added",
                new { inputId = input.Id, kind = input.Kind, content = input.Content, requirementVersion = task.RequirementVersion }, now);

            if (task.Status == TaskStatus.Submitted && task.SelectedAgentProfileId is null && !string.IsNullOrWhiteSpace(task.WaitingReason))
            {
                if (await OrchestrationWorkPlanner.TryBuildDispatchPlanAsync(db, task, $"input:{input.Id:N}", now, ct) is { } plan)
                    queue.AddWork(db, plan);
            }
            else if (task.Status == TaskStatus.WaitingInput)
            {
                if (task.SelectedAgentProfileId is { } workerId)
                {
                    var maxGen = await db.WorkItems.Where(x => x.TaskId == task.Id).Select(x => (int?)x.Generation).MaxAsync(ct) ?? 1;
                    var plan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, workerId, maxGen + 1, $"input:{input.Id:N}", ct, resumeWaitingRun: true);
                    task.Status = TaskStatus.Queued;
                    task.WaitingReason = null;
                    queue.AddWork(db, plan);
                }
                else
                {
                    task.Status = TaskStatus.Submitted;
                    task.WaitingReason = null;
                    if (await OrchestrationWorkPlanner.TryBuildDispatchPlanAsync(db, task, $"input:{input.Id:N}", now, ct) is { } plan)
                        queue.AddWork(db, plan);
                }
            }
            else if (task.Status is TaskStatus.Verifying or TaskStatus.Ready || (task.Status == TaskStatus.Completed && request.Kind == TaskInputKind.Continue))
            {
                // New requirements invalidate prior pending validation or ready/completed results.
                var pendingValidate = await db.WorkItems.Where(x => x.TaskId == task.Id && x.Kind == WorkItemKind.Validate && x.Status == WorkItemStatus.Pending).ToListAsync(ct);
                foreach (var v in pendingValidate) { v.Status = WorkItemStatus.Cancelled; v.ProcessExitConfirmed = true; }

                if (task.SelectedAgentProfileId is { } workerId)
                {
                    var maxGen = await db.WorkItems.Where(x => x.TaskId == task.Id).Select(x => (int?)x.Generation).MaxAsync(ct) ?? 1;
                    var plan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, workerId, maxGen + 1, $"input:{input.Id:N}", ct);
                    task.Status = TaskStatus.Queued;
                    task.WaitingReason = null;
                    queue.AddWork(db, plan);
                }
            }

            var result = TaskProjection.ToInputDto(input);
            Receipts.Add(db, request.OperationId, scope, request, result);
            await db.SaveChangesAsync(ct);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<TaskDto> CancelAsync(Guid id, TaskMutationRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:cancel:{id}";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            var allowed = TaskPresentation.AllowedActions(task.Status, task.CancellationRequested, task.DeliveryStatus);
            ConfigurationService.Require(allowed.Contains(TaskAction.Cancel), "当前任务状态不允许停止执行。");

            var now = Now;
            var activeWorks = await db.WorkItems.Where(x => x.TaskId == id &&
                (x.Status == WorkItemStatus.Pending || x.Status == WorkItemStatus.Leased || x.Status == WorkItemStatus.Running || x.Status == WorkItemStatus.Reconciling))
                .ToListAsync(ct);

            var hasRunningWork = false;
            foreach (var work in activeWorks)
            {
                work.CancellationRequested = true;
                if (work.Status == WorkItemStatus.Pending)
                {
                    work.Status = WorkItemStatus.Cancelled;
                    work.ProcessExitConfirmed = true;
                }
                else
                {
                    hasRunningWork = true;
                }
            }

            if (hasRunningWork)
            {
                task.CancellationRequested = true;
                if (task.CurrentRunId is { } runId && await db.Runs.FindAsync([runId], ct) is { } run &&
                    run.Status is RunStatus.Preparing or RunStatus.Running or RunStatus.Waiting)
                    run.Status = RunStatus.Cancelling;
                OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.cancel_requested", new { }, now);
            }
            else
            {
                task.CancellationRequested = false;
                task.Status = TaskStatus.Cancelled;
                task.WaitingReason = null;
                OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, task.CurrentRunId, null, "task.cancelled", new { immediate = true }, now);
            }
            task.UpdatedAtUtc = now;

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    public async Task<TaskDto> RetryAsync(Guid id, TaskMutationRequest request, CancellationToken ct = default)
    {
        var (dto, batch) = await store.WriteAsync(async db =>
        {
            var scope = $"task:retry:{id}";
            if (await Receipts.FindAsync<TaskDto>(db, request.OperationId, scope, request, ct) is { } previous)
                return (previous, new TaskNotificationBatch([], []));

            var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
            Receipts.CheckVersion(task.Version, request.ExpectedVersion);
            var allowed = TaskPresentation.AllowedActions(task.Status, task.CancellationRequested, task.DeliveryStatus);
            ConfigurationService.Require(allowed.Contains(TaskAction.Retry), "当前任务状态不允许重试。");

            var now = Now;
            task.CancellationRequested = false;
            task.WaitingReason = null;
            task.UpdatedAtUtc = now;

            if (task.SelectedAgentProfileId is { } workerId)
            {
                var maxGen = await db.WorkItems.Where(x => x.TaskId == task.Id).Select(x => (int?)x.Generation).MaxAsync(ct) ?? 1;
                var plan = await OrchestrationWorkPlanner.BuildExecutePlanAsync(db, task, workerId, maxGen + 1, $"retry:{request.OperationId:N}", ct);
                task.Status = TaskStatus.Queued;
                queue.AddWork(db, plan);
            }
            else
            {
                task.Status = TaskStatus.Submitted;
                if (await OrchestrationWorkPlanner.TryBuildDispatchPlanAsync(db, task, $"retry:{request.OperationId:N}", now, ct) is { } plan)
                    queue.AddWork(db, plan);
            }

            OrchestrationCompletionPolicy.AddTaskEvent(db, task.Id, null, null, "task.retried", new { status = task.Status }, now);

            await db.SaveChangesAsync(ct);
            var result = TaskProjection.ToTaskDto(task);
            Receipts.Add(db, request.OperationId, scope, request, result);
            var newEvents = db.Events.Local.Where(e => e.TaskId == task.Id).Select(TaskProjection.ToEventDto).ToArray();
            var cards = await TaskProjection.BuildCardsAsync(db, [task], ct);
            return (result, new TaskNotificationBatch(newEvents, cards));
        }, ct);
        await NotifySafeAsync(batch);
        return dto;
    }

    private static async Task<IQueryable<TaskRecord>> BuildFilteredQueryAsync(OrchestrationDbContext db, string? search,
        Guid? projectId, RepositoryType? repositoryType, TaskStatus? status, CancellationToken ct)
    {
        var query = db.Tasks.AsNoTracking().AsQueryable();
        if (projectId is { } pid) query = query.Where(x => x.ProjectId == pid);
        if (repositoryType is { } repoType)
        {
            var projectIds = await db.Projects.AsNoTracking().Where(x => x.RepositoryType == repoType).Select(x => x.Id).ToListAsync(ct);
            query = query.Where(x => projectIds.Contains(x.ProjectId));
        }
        if (status is { } target) query = query.Where(x => x.Status == target);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(x => x.DisplayNumber.ToLower().Contains(term) || x.Title.ToLower().Contains(term));
        }
        return query;
    }
}
