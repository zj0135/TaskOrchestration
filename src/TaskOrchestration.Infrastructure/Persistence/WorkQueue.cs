using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class WorkQueue(DatabaseStore store, RunnerConnectionOptions timing, IWorkCompletionPolicy policy, TimeProvider clock, ITaskEventNotifier? notifier = null)
{
    private static readonly WorkItemStatus[] Occupying = [WorkItemStatus.Leased, WorkItemStatus.Running, WorkItemStatus.Reconciling];
    private DateTimeOffset Now => clock.GetUtcNow();
    private async Task NotifySafeAsync(TaskNotificationBatch batch)
    {
        if (notifier is null || (batch.Events.Length == 0 && batch.UpdatedTasks.Length == 0)) return;
        try { await notifier.PublishAsync(batch, CancellationToken.None); } catch { }
    }
    private static async Task<TaskNotificationBatch> BuildBatchAsync(OrchestrationDbContext db, IEnumerable<TaskEventRecord> events, IEnumerable<Guid> taskIds, CancellationToken ct)
    {
        var taskEvents = events.Where(e => e.TaskId.HasValue).Select(TaskProjection.ToEventDto).ToArray();
        var ids = taskIds.Concat(events.Where(e => e.TaskId.HasValue).Select(e => e.TaskId!.Value)).Distinct().ToArray();
        var tasks = ids.Length == 0 ? [] : await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(ct);
        var cards = await TaskProjection.BuildCardsAsync(db, tasks, ct);
        return new(taskEvents, cards);
    }

    public Task<OperationDto> StartProbeAsync(Guid agentId, StartOperationRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var scope = $"probe:{agentId}";
        if (await Receipts.FindAsync<OperationDto>(db, request.OperationId, scope, request, ct) is { } cached) return cached;
        var agent = await db.AgentProfiles.FindAsync([agentId], ct) ?? throw ConfigurationService.NotFound("Agent");
        Receipts.CheckVersion(agent.Version, request.ExpectedVersion);
        var work = AddWork(db, new(WorkItemKind.ProbeAgent, $"probe:{request.OperationId}", JsonData.Element(new AgentProbeWork(ConfigurationService.ToDto(agent))), AgentProfileId: agentId));
        var response = ToOperation(work);
        Receipts.Add(db, request.OperationId, scope, request, response);
        return response;
    }, ct);

    public Task<OperationDto> RefreshBranchesAsync(Guid projectId, StartOperationRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var scope = $"branches:{projectId}";
        if (await Receipts.FindAsync<OperationDto>(db, request.OperationId, scope, request, ct) is { } cached) return cached;
        var project = await db.Projects.FindAsync([projectId], ct) ?? throw ConfigurationService.NotFound("Project");
        Receipts.CheckVersion(project.Version, request.ExpectedVersion);
        var work = AddWork(db, new(WorkItemKind.QueryBranches, $"branches:{request.OperationId}", JsonData.Element(new BranchQueryWork(ConfigurationService.ToDto(project))), ProjectId: projectId));
        var response = ToOperation(work);
        Receipts.Add(db, request.OperationId, scope, request, response);
        return response;
    }, ct);

    public async Task<OperationDto> OperationAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        return ToOperation(await db.WorkItems.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Operation"));
    }

    public Task<WorkItemDto> EnqueueAsync(WorkPlan plan, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var existing = await db.WorkItems.SingleOrDefaultAsync(x => x.IdempotencyKey == plan.IdempotencyKey, ct);
        if (existing is not null)
        {
            if (existing.Kind != plan.Kind || existing.TaskId != plan.TaskId || existing.AgentProfileId != plan.AgentProfileId || existing.PayloadJson != plan.Payload.GetRawText())
                throw new DomainException("idempotency_conflict", "Work idempotency key has different contents.", 409);
            return ToDto(existing);
        }
        return ToDto(AddWork(db, plan));
    }, ct);

    public async Task<ClaimWorkResponse> ClaimAsync(ClaimWorkRequest request, CancellationToken ct = default)
    {
        var (response, batch) = await store.WriteAsync(async db =>
        {
            ValidateRunnerId(request.RunnerId);
            ConfigurationService.Require(request.AvailableSlots is > 0 and <= 256 && request.SupportedKinds is { Length: > 0 } && request.SupportedKinds.All(Enum.IsDefined), "Invalid available slots or supported kinds.");
            var now = Now;
            var settings = await ConfigurationService.RuntimeAsync(db, ct);
            var active = await db.WorkItems.Where(x => Occupying.Contains(x.Status)).ToListAsync(ct);
            // Reconciling leases still consume capacity; expiration is not proof of process exit.
            var total = active.Count;
            var ordinary = active.Count(x => x.Kind != WorkItemKind.Dispatch);
            var agents = await db.AgentProfiles.ToDictionaryAsync(x => x.Id, ct);
            var claimed = new List<ClaimedWorkDto>();
            var events = new List<TaskEventRecord>();
            var touchedTasks = new HashSet<Guid>();
            var candidates = await db.WorkItems.Where(x => x.Status == WorkItemStatus.Pending && x.AvailableAtUtc <= now && request.SupportedKinds.Contains(x.Kind))
                .OrderByDescending(x => x.Kind == WorkItemKind.Dispatch).ThenBy(x => x.AvailableAtUtc).ThenBy(x => x.CreatedAtUtc).ToListAsync(ct);
            var activeDeliverTargets = new HashSet<string>(active.Select(DeliveryTargetKey).Where(k => k is not null)!, StringComparer.OrdinalIgnoreCase);
            foreach (var work in candidates)
            {
                if (total >= settings.MaxConcurrentRuns || claimed.Count >= request.AvailableSlots) break;
                if (work.Kind != WorkItemKind.Dispatch && ordinary >= settings.MaxConcurrentRuns - settings.DispatcherReservedSlots) continue;
                if (work.TaskId is { } workTaskId && active.Any(x => x.TaskId == workTaskId)) continue;
                var deliverTarget = DeliveryTargetKey(work);
                if (deliverTarget is not null && activeDeliverTargets.Contains(deliverTarget)) continue;
                AgentProfileDto? profile = null;
                if (work.AgentProfileId is { } agentId)
                {
                    if (!agents.TryGetValue(agentId, out var agent)) continue;
                    if (!agent.Enabled && work.Kind != WorkItemKind.ProbeAgent) continue;
                    if (active.Count(x => x.AgentProfileId == agentId) >= agent.MaxConcurrency) continue;
                    profile = work.Kind == WorkItemKind.ProbeAgent ? JsonData.Read<AgentProbeWork>(work.PayloadJson).Agent : ConfigurationService.ToDto(agent);
                }
                var effective = ConfigurationService.EffectiveSettings(settings, profile);
                var token = Guid.NewGuid();
                var leaseExpiry = now.AddSeconds(timing.LeaseSeconds);
                var version = work.Version;
                var changed = await db.WorkItems.Where(x => x.Id == work.Id && x.Status == WorkItemStatus.Pending && x.Version == version)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, WorkItemStatus.Leased).SetProperty(x => x.LeaseOwner, request.RunnerId)
                        .SetProperty(x => x.LeaseToken, token).SetProperty(x => x.LeaseExpiresAtUtc, leaseExpiry)
                        .SetProperty(x => x.SettingsSnapshotJson, JsonData.Write(effective)).SetProperty(x => x.Version, version + 1), ct);
                if (changed != 1) continue;
                // ExecuteUpdate bypasses tracking; reload before any further tracked mutation.
                await db.Entry(work).ReloadAsync(ct);
                if (work.TaskId is { } taskId && profile is not null && work.Kind is WorkItemKind.Dispatch or WorkItemKind.Execute)
                {
                    var task = await db.Tasks.FindAsync([taskId], ct);
                    if (task is not null)
                    {
                        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct);
                        var maxAttempt = await db.Runs.Where(x => x.TaskId == taskId).Select(x => (int?)x.Attempt).MaxAsync(ct) ?? 0;
                        var run = new RunRecord
                        {
                            Id = Guid.NewGuid(),
                            TaskId = taskId,
                            Role = work.Kind == WorkItemKind.Dispatch ? AgentRole.Dispatcher : AgentRole.Worker,
                            Attempt = maxAttempt + 1,
                            AgentProfileId = profile.Id,
                            RunnerId = request.RunnerId,
                            RequirementVersion = task.RequirementVersion,
                            ConfigurationSnapshotJson = JsonData.Write(new { project = ConfigurationService.ToDto(project), agent = profile, settings = effective }),
                            Status = RunStatus.Preparing,
                            StartedAtUtc = now,
                            LastHeartbeatAtUtc = now
                        };
                        db.Runs.Add(run);
                        work.RunId = run.Id;
                        task.CurrentRunId = run.Id;
                        task.Status = work.Kind == WorkItemKind.Dispatch ? TaskStatus.Dispatching : TaskStatus.Running;
                        task.UpdatedAtUtc = now;
                        touchedTasks.Add(taskId);
                    }
                }
                active.Add(work); total++; if (work.Kind != WorkItemKind.Dispatch) ordinary++;
                if (deliverTarget is not null) activeDeliverTargets.Add(deliverTarget);
                claimed.Add(new(ToDto(work), Lease(work), leaseExpiry, effective));
                events.Add(AddEvent(db, work, "work.claimed", new { request.RunnerId, work.Generation }));
            }
            await TouchRunnerAsync(db, request.RunnerId, null, now, ct);
            await db.SaveChangesAsync(ct);
            return (new ClaimWorkResponse([.. claimed], 1000), await BuildBatchAsync(db, events, touchedTasks, ct));
        }, ct);
        await NotifySafeAsync(batch);
        return response;
    }

    public Task<RunnerHeartbeatResponse> HeartbeatAsync(RunnerHeartbeatRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        ValidateRunnerId(request.RunnerId);
        ConfigurationService.Require(request.ActiveWork is { Length: <= 256 }, "Invalid active work list.");
        var now = Now;
        var leases = new List<LeaseRenewalDto>();
        foreach (var active in request.ActiveWork)
        {
            var work = await db.WorkItems.FindAsync([active.Lease.WorkItemId], ct);
            var valid = request.RunnerId == active.Lease.RunnerId && IsValid(work, active.Lease, now);
            if (valid)
            {
                work!.Status = WorkItemStatus.Running;
                work.LeaseExpiresAtUtc = now.AddSeconds(timing.LeaseSeconds);
            }
            leases.Add(new(active.Lease, valid, valid ? work!.LeaseExpiresAtUtc : null));
        }
        await TouchRunnerAsync(db, request.RunnerId, JsonData.Write(request.ActiveWork), now, ct);
        return new RunnerHeartbeatResponse([.. leases], now);
    }, ct);

    public async Task<WorkControlDto> ControlAsync(LeaseReference lease, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var work = await db.WorkItems.FindAsync([lease.WorkItemId], ct) ?? throw ConfigurationService.NotFound("Work item");
        if (!IsValid(work, lease, Now)) return new(false, false, work.LeaseExpiresAtUtc, []);
        TaskRecord? task = work.TaskId is { } taskId ? await db.Tasks.FindAsync([taskId], ct) : null;
        var pending = work.TaskId is null ? [] : await db.TaskInputs.Where(x => x.TaskId == work.TaskId && x.DeliveryStatus == InputDeliveryStatus.Pending).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct);
        return new(true, work.CancellationRequested || task?.CancellationRequested == true, work.LeaseExpiresAtUtc,
            pending.Select(x => new TaskInputDto(x.Id, x.TaskId, x.OperationId, x.Kind, x.Content, x.RequirementVersion, x.DeliveryStatus, x.CreatedAtUtc)).ToArray());
    }

    public Task<bool> AcknowledgeInputAsync(AcknowledgeInputRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var work = await GetValidAsync(db, request.Lease, ct);
        var input = await db.TaskInputs.FindAsync([request.InputId], ct) ?? throw ConfigurationService.NotFound("Input");
        ConfigurationService.Require(input.TaskId == work.TaskId && request.Status is InputDeliveryStatus.Sent or InputDeliveryStatus.Acknowledged or InputDeliveryStatus.Uncertain, "Invalid input acknowledgement.");
        if (input.DeliveryStatus != InputDeliveryStatus.Acknowledged) input.DeliveryStatus = request.Status;
        if (request.Status == InputDeliveryStatus.Acknowledged && work.RunId is { } rid && await db.Runs.FindAsync([rid], ct) is { } run)
        {
            run.LastAcknowledgedInputId = input.Id;
            if (work.Kind == WorkItemKind.Execute) run.RequirementVersion = Math.Max(run.RequirementVersion, input.RequirementVersion);
        }
        return true;
    }, ct);

    public async Task<ReportEventsResponse> ReportEventsAsync(ReportEventsRequest request, CancellationToken ct = default)
    {
        var (response, batch) = await store.WriteAsync(async db =>
        {
            ConfigurationService.Require(request.Events is { Length: > 0 and <= 100 }, "Event batch size must be 1..100.");
            var acknowledged = new List<Guid>();
            var added = new List<TaskEventRecord>();
            foreach (var item in request.Events)
            {
                ConfigurationService.Require(item.SourceEventId != Guid.Empty && !string.IsNullOrWhiteSpace(item.Type) && item.Payload.GetRawText().Length <= 65536, "Invalid event identity/type/payload size.");
                var hash = JsonData.Hash(item);
                var duplicate = db.Events.Local.FirstOrDefault(x => x.SourceEventId == item.SourceEventId) ?? await db.Events.SingleOrDefaultAsync(x => x.SourceEventId == item.SourceEventId, ct);
                if (duplicate is not null)
                {
                    if (duplicate.SourceHash != hash) throw new DomainException("idempotency_conflict", "Event id already has different contents.", 409);
                    acknowledged.Add(item.SourceEventId); continue;
                }
                var work = await GetReportOwnerAsync(db, item.Lease, ct);
                ConfigurationService.Require(item.TaskId == work.TaskId && item.RunId == work.RunId, "Event task/run do not match work ownership.");
                var record = new TaskEventRecord
                {
                    SourceEventId = item.SourceEventId,
                    WorkItemId = work.Id,
                    TaskId = work.TaskId,
                    RunId = work.RunId,
                    Type = item.Type,
                    PayloadJson = item.Payload.GetRawText(),
                    SourceHash = hash,
                    IsReplay = item.IsReplay,
                    CreatedAtUtc = Now
                };
                db.Events.Add(record);
                added.Add(record);
                acknowledged.Add(item.SourceEventId);
            }
            await db.SaveChangesAsync(ct);
            return (new ReportEventsResponse([.. acknowledged]), await BuildBatchAsync(db, added, [], ct));
        }, ct);
        await NotifySafeAsync(batch);
        return response;
    }

    public async Task<CompletionResponse> CompleteAsync(CompleteWorkRequest request, CancellationToken ct = default)
    {
        var (response, batch) = await store.WriteAsync(async db =>
        {
            ConfigurationService.Require(request.OperationId != Guid.Empty && request.Status is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled, "Completion needs an operationId and terminal work status.");
            ConfigurationService.Require(request.Result.ValueKind != JsonValueKind.Undefined, "Completion result is required.");
            var work = await db.WorkItems.FindAsync([request.Lease.WorkItemId], ct) ?? throw ConfigurationService.NotFound("Work item");
            var hash = JsonData.Hash(request);
            if (work.CompletionOperationId is not null)
            {
                if (work.CompletionOperationId != request.OperationId || work.CompletionHash != hash) throw new DomainException("idempotency_conflict", "Work was completed with a different result.", 409);
                return (new CompletionResponse(work.Id, work.Status), new TaskNotificationBatch([], []));
            }
            if (!IsValid(work, request.Lease, Now)) throw StaleLease();
            if (!request.ProcessExitConfirmed)
            {
                work.Status = WorkItemStatus.Reconciling;
                work.LastErrorJson = request.Error is null ? null : JsonData.Write(request.Error);
                work.CompletionOperationId = request.OperationId;
                work.CompletionHash = hash;
                var unconfirmed = AddEvent(db, work, "work.exit_unconfirmed", new { work.Id });
                await db.SaveChangesAsync(ct);
                return (new CompletionResponse(work.Id, work.Status), await BuildBatchAsync(db, [unconfirmed], [], ct));
            }
            if (request.Status == WorkItemStatus.Failed && request.Error is null) throw new DomainException("validation_failed", "Failed work requires an error.");
            // A release RPC may have failed. Confirmed completion must release ownership before planning the next turn.
            if (work.RunId is { } completedRun)
                foreach (var workspace in await db.Workspaces.Where(x => x.OwningRunId == completedRun).ToListAsync(ct))
                    workspace.OwningRunId = null;
            var transition = policy is OrchestrationCompletionPolicy
                ? await OrchestrationCompletionPolicy.PlanAsync(db, work, request, Now, ct)
                : policy.Plan(ToDto(work), request);
            if (work.Kind == WorkItemKind.QueryBranches && request.Status == WorkItemStatus.Succeeded)
            {
                var snapshot = JsonData.Read<BranchQueryWork>(work.PayloadJson).Project;
                var result = request.Result.Deserialize<BranchListDto>(JsonData.Options) ?? throw new DomainException("invalid_branch_result", "Missing branch result.");
                ConfigurationService.Require(result.ProjectId == snapshot.Id && result.ProjectVersion == snapshot.Version && result.Branches is not null &&
                    result.Branches.All(x => x.RepositoryType == snapshot.RepositoryType && !string.IsNullOrWhiteSpace(x.Key) && !string.IsNullOrWhiteSpace(x.Location)) &&
                    result.Branches.Select(x => x.Key).Distinct().Count() == result.Branches.Length, "Branch result does not match the claimed project.");
                var project = await db.Projects.FindAsync([snapshot.Id], ct) ?? throw ConfigurationService.NotFound("Project");
                var cache = project.BranchCacheJson is null ? null : JsonData.Read<BranchListDto>(project.BranchCacheJson);
                var previousWork = cache?.OperationId is { } previousId ? await db.WorkItems.FindAsync([previousId], ct) : null;
                if (project.Version == snapshot.Version && (previousWork is null || previousWork.CreatedAtUtc <= work.CreatedAtUtc))
                    project.BranchCacheJson = JsonData.Write(result with { RefreshedAtUtc = Now, OperationId = work.Id });
            }
            var newerProbeCompleted = work.Kind == WorkItemKind.ProbeAgent && await db.WorkItems.AnyAsync(x => x.AgentProfileId == work.AgentProfileId &&
                x.Kind == WorkItemKind.ProbeAgent && x.CreatedAtUtc > work.CreatedAtUtc &&
                (x.Status == WorkItemStatus.Succeeded || x.Status == WorkItemStatus.Failed || x.Status == WorkItemStatus.Cancelled), ct);
            if (work.Kind == WorkItemKind.ProbeAgent && request.Status == WorkItemStatus.Succeeded && !newerProbeCompleted)
            {
                var snapshot = JsonData.Read<AgentProbeWork>(work.PayloadJson);
                var capability = request.Result.Deserialize<AgentCapabilitySnapshot>(JsonData.Options) ?? throw new DomainException("invalid_probe_result", "Missing capability snapshot.");
                ConfigurationService.Require(capability.ProtocolVersion == 1, "Probe returned an unsupported protocol version.");
                var row = await db.AgentProfiles.FindAsync([snapshot.Agent.Id], ct) ?? throw ConfigurationService.NotFound("Agent");
                row.LastProbeJson = JsonData.Write(new AgentProbeDto(row.Id, snapshot.Agent.Version, request.Lease.RunnerId, Now, true, capability, null));
                // Probe metadata is not a configuration edit: keep the configuration concurrency version unchanged.
            }
            else if (work.Kind == WorkItemKind.ProbeAgent && work.AgentProfileId is { } agentId && !newerProbeCompleted)
            {
                var row = await db.AgentProfiles.FindAsync([agentId], ct);
                if (row is not null) row.LastProbeJson = JsonData.Write(new AgentProbeDto(agentId, JsonData.Read<AgentProbeWork>(work.PayloadJson).Agent.Version, request.Lease.RunnerId, Now, false, null, request.Error));
            }
            work.Status = request.Status; work.ResultJson = request.Result.GetRawText(); work.LastErrorJson = request.Error is null ? null : JsonData.Write(request.Error);
            work.ProcessExitConfirmed = true; work.CompletionOperationId = request.OperationId; work.CompletionHash = hash;
            var touched = new HashSet<Guid>();
            if (transition.TaskStatus is { } status && work.TaskId is { } id)
            {
                var task = await db.Tasks.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Task");
                task.Status = status; task.UpdatedAtUtc = Now;
                touched.Add(id);
            }
            foreach (var next in transition.NextWork)
                if (!await db.WorkItems.AnyAsync(x => x.IdempotencyKey == next.IdempotencyKey, ct)) AddWork(db, next);
            var completedEvent = AddEvent(db, work, "work.completed", new { request.Status, request.ProcessExitConfirmed });
            var effective = JsonData.Read<RuntimeSettingsDto>(work.SettingsSnapshotJson!);
            // Only a probe has no repository side effects. Other stages need explicit retry/reconciliation policies.
            if (work.Kind == WorkItemKind.ProbeAgent && request.Status == WorkItemStatus.Failed && request.Error?.Code == "agent_transient" && work.RetryCount < effective.TransientRetryLimit)
            {
                var retry = AddWork(db, new(work.Kind, $"retry:{work.IdempotencyKey}:{work.RetryCount + 1}", JsonData.Read<JsonElement>(work.PayloadJson), work.TaskId, work.AgentProfileId,
                    work.ProjectId, work.RunId, Now.AddSeconds(Math.Min(60, Math.Pow(2, work.RetryCount + 1)))));
                retry.RetryCount = work.RetryCount + 1; retry.RetryOfWorkItemId = work.Id;
            }
            await db.SaveChangesAsync(ct);
            var newEvents = db.Events.Local.Where(e => e.EventId > 0 || e == completedEvent).ToArray();
            return (new CompletionResponse(work.Id, work.Status), await BuildBatchAsync(db, newEvents, touched, ct));
        }, ct);
        await NotifySafeAsync(batch);
        return response;
    }

    public Task<bool> UpdateRunStateAsync(Guid runId, UpdateRunStateRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var work = await GetValidAsync(db, request.Lease, ct);
        ConfigurationService.Require(work.RunId == runId, "Run does not belong to this lease.");
        var run = await db.Runs.FindAsync([runId], ct) ?? throw ConfigurationService.NotFound("Run");
        if (!string.IsNullOrWhiteSpace(request.SessionId)) run.SessionId = request.SessionId;
        if (request.Status is { } status) run.Status = status;
        if (request.ActiveElapsedMilliseconds is { } elapsed) run.ActiveElapsedMilliseconds = Math.Max(run.ActiveElapsedMilliseconds, elapsed);
        if (request.WorkspaceId is { } workspaceId) run.WorkspaceId = workspaceId;
        if (!string.IsNullOrWhiteSpace(request.BaseRevision)) run.BaseRevision = request.BaseRevision;
        run.LastHeartbeatAtUtc = Now;
        return true;
    }, ct);

    public async Task<int> StartupReconcileAsync(CancellationToken ct = default) => await ReconcileExpiredAsync(ct);

    public async Task<int> ReconcileExpiredAsync(CancellationToken ct = default)
    {
        var (count, batch) = await store.WriteAsync(async db =>
        {
            var now = Now;
            var events = new List<TaskEventRecord>();
            var touched = new HashSet<Guid>();
            var expired = await db.WorkItems.Where(x => (x.Status == WorkItemStatus.Leased || x.Status == WorkItemStatus.Running) && x.LeaseExpiresAtUtc <= now).ToListAsync(ct);
            foreach (var work in expired)
            {
                work.Status = WorkItemStatus.Reconciling;
                events.Add(AddEvent(db, work, "work.lease_expired", new { work.LeaseOwner, work.Generation }));
                if (work.RunId is { } rid && await db.Runs.FindAsync([rid], ct) is { } run && run.Status is RunStatus.Preparing or RunStatus.Running or RunStatus.Cancelling)
                    run.Status = RunStatus.Interrupted;
                if (work.TaskId is { } tid) touched.Add(tid);
            }
            await db.SaveChangesAsync(ct);
            return (expired.Count, await BuildBatchAsync(db, events, touched, ct));
        }, ct);
        await NotifySafeAsync(batch);
        return count;
    }

    public async Task<ReconcileRunnerResponse> ReconcileRunnerAsync(ReconcileRunnerRequest request, CancellationToken ct = default)
    {
        var (response, batch) = await store.WriteAsync(async db =>
        {
            ValidateRunnerId(request.RunnerId);
            ConfigurationService.Require(request.Manifests is { Length: <= 256 }, "Invalid manifest list.");
            var now = Now;
            var decisions = new List<ReconcileDecisionDto>();
            var events = new List<TaskEventRecord>();
            var touched = new HashSet<Guid>();

            foreach (var report in request.Manifests)
            {
                var work = await db.WorkItems.FindAsync([report.Lease.WorkItemId], ct);
                if (work is null || work.LeaseOwner != request.RunnerId || work.LeaseToken != report.Lease.LeaseToken || work.Generation != report.Lease.Generation)
                {
                    decisions.Add(new(report.Lease.WorkItemId, false, true, null, "lease_stale_or_reclaimed"));
                    continue;
                }

                if (work.Status is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled)
                {
                    decisions.Add(new(work.Id, false, true, null, "work_already_terminal"));
                    continue;
                }

                var task = work.TaskId is { } tid ? await db.Tasks.FindAsync([tid], ct) : null;
                var run = work.RunId is { } rid ? await db.Runs.FindAsync([rid], ct) : null;

                if (report.ProcessAlive && !report.ProcessExitConfirmed && work.Status is WorkItemStatus.Leased or WorkItemStatus.Running)
                {
                    work.Status = WorkItemStatus.Running;
                    work.LeaseExpiresAtUtc = now.AddSeconds(timing.LeaseSeconds);
                    if (run is not null) run.LastHeartbeatAtUtc = now;
                    var cancel = work.CancellationRequested || task?.CancellationRequested == true;
                    events.Add(AddEvent(db, work, "runner.reconciled_running", new { work.Id, runId = work.RunId }));
                    if (task is not null) touched.Add(task.Id);
                    decisions.Add(new(work.Id, true, cancel, work.LeaseExpiresAtUtc, null));
                    continue;
                }

                if (report.ProcessAlive && !report.ProcessExitConfirmed)
                {
                    decisions.Add(new(work.Id, false, true, null, "lease_reconciling_stop_required"));
                    continue;
                }

                if (report.ProcessExitConfirmed && (work.Status == WorkItemStatus.Reconciling || report.Status == RunStatus.Interrupted))
                {
                    if (task is not null)
                        foreach (var input in await db.TaskInputs.Where(x => x.TaskId == task.Id && x.DeliveryStatus == InputDeliveryStatus.Sent).ToListAsync(ct))
                            input.DeliveryStatus = InputDeliveryStatus.Uncertain;
                    ApplyInterruptedReconciliation(db, work, task, run, now, events);
                    if (task is not null)
                    {
                        if (task.CurrentRunId is { } crid)
                        {
                            var owned = await db.Workspaces.Where(w => w.TaskId == task.Id && w.OwningRunId == crid).ToListAsync(ct);
                            foreach (var w in owned) w.OwningRunId = null;
                        }
                        if (work.RunId is { } wrid)
                        {
                            var owned = await db.Workspaces.Where(w => w.OwningRunId == wrid).ToListAsync(ct);
                            foreach (var w in owned) w.OwningRunId = null;
                        }
                        touched.Add(task.Id);
                    }
                    decisions.Add(new(work.Id, false, false, null, "reconciled_interrupted"));
                    continue;
                }

                decisions.Add(new(work.Id, work.Status is WorkItemStatus.Leased or WorkItemStatus.Running, false, work.LeaseExpiresAtUtc, null));
            }

            await TouchRunnerAsync(db, request.RunnerId, null, now, ct);
            await db.SaveChangesAsync(ct);
            return (new ReconcileRunnerResponse([.. decisions]), await BuildBatchAsync(db, events, touched, ct));
        }, ct);
        await NotifySafeAsync(batch);
        return response;
    }

    private void ApplyInterruptedReconciliation(OrchestrationDbContext db, WorkItemRecord work, TaskRecord? task,
        RunRecord? run, DateTimeOffset now, List<TaskEventRecord> events)
    {
        var cancelRequested = work.CancellationRequested || task?.CancellationRequested == true;
        work.Status = cancelRequested ? WorkItemStatus.Cancelled : WorkItemStatus.Failed;
        work.ProcessExitConfirmed = true;
        work.LastErrorJson ??= JsonData.Write(new ApiError("about:blank", "runner_crashed", 500, "runner_crashed",
            "Runner or Agent exited unexpectedly; process termination confirmed.", work.Id.ToString("N")));

        if (run is not null)
        {
            run.Status = cancelRequested ? RunStatus.Cancelled : RunStatus.Interrupted;
            run.FinishedAtUtc ??= now;
        }

        if (task is null) return;
        task.UpdatedAtUtc = now;

        if (work.Kind == WorkItemKind.Deliver)
        {
            task.CancellationRequested = false;
            task.DeliveryStatus = DeliveryStatus.Uncertain;
            task.Status = TaskStatus.Delivering;
            task.WaitingReason = "交付执行进程在确认结果前中断，远端状态待核实，请先点击“核实远端交付”。";
            events.Add(AddEvent(db, work, "task.delivery_uncertain", new { target = "", message = task.WaitingReason }));
        }
        else if (cancelRequested)
        {
            task.CancellationRequested = false;
            task.Status = TaskStatus.Cancelled;
            task.WaitingReason = null;
            events.Add(AddEvent(db, work, "task.cancelled", new { reconciled = true }));
        }
        else
        {
            task.Status = TaskStatus.Failed;
            task.WaitingReason = "执行器或 Agent 进程异常中断，已确认旧进程退出并保留运行历史与现场，可点击重试恢复。";
            events.Add(AddEvent(db, work, "task.interrupted", new { message = task.WaitingReason, workKind = work.Kind.ToString() }));
        }
    }

    public Task<string> AllocateTaskNumberAsync(CancellationToken ct = default) => store.WriteAsync(db => AllocateTaskNumberAsync(db, ct), ct);
    internal static async Task<string> AllocateTaskNumberAsync(OrchestrationDbContext db, CancellationToken ct)
    {
        var sequence = await db.NumberSequences.SingleAsync(x => x.Id == "tasks", ct);
        return $"T-{sequence.NextValue++}";
    }

    internal WorkItemRecord AddWork(OrchestrationDbContext db, WorkPlan plan)
    {
        ConfigurationService.Require(!string.IsNullOrWhiteSpace(plan.IdempotencyKey) && Enum.IsDefined(plan.Kind), "Work kind and idempotency key are required.");
        var row = new WorkItemRecord
        {
            Id = Guid.NewGuid(),
            TaskId = plan.TaskId,
            RunId = plan.RunId,
            AgentProfileId = plan.AgentProfileId,
            ProjectId = plan.ProjectId,
            Kind = plan.Kind,
            Generation = Math.Max(1, plan.Generation),
            IdempotencyKey = plan.IdempotencyKey,
            PayloadJson = plan.Payload.GetRawText(),
            CreatedAtUtc = Now,
            AvailableAtUtc = plan.AvailableAtUtc ?? Now,
            Status = WorkItemStatus.Pending
        };
        db.WorkItems.Add(row);
        AddEvent(db, row, "work.queued", new { row.Kind });
        return row;
    }
    private TaskEventRecord AddEvent(OrchestrationDbContext db, WorkItemRecord work, string type, object payload)
    {
        var record = new TaskEventRecord
        { SourceEventId = Guid.NewGuid(), WorkItemId = work.Id, TaskId = work.TaskId, RunId = work.RunId, Type = type, PayloadJson = JsonData.Write(payload), CreatedAtUtc = Now };
        db.Events.Add(record);
        return record;
    }
    public async Task EnsureValidLeaseAsync(LeaseReference lease, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        await GetValidAsync(db, lease, ct);
    }

    public async Task EnsureArtifactOwnerAsync(LeaseReference lease, Guid taskId, Guid runId, ArtifactKind kind, CancellationToken ct)
    {
        await using var db = store.CreateContext();
        var work = kind == ArtifactKind.Delivery ? await GetReportOwnerAsync(db, lease, ct) : await GetValidAsync(db, lease, ct);
        ConfigurationService.Require(work.TaskId == taskId && work.RunId == runId &&
            (kind != ArtifactKind.Delivery || work.Kind == WorkItemKind.Deliver), "Artifact does not belong to this work.");
    }

    private async Task<WorkItemRecord> GetReportOwnerAsync(OrchestrationDbContext db, LeaseReference lease, CancellationToken ct)
    {
        var work = await db.WorkItems.FindAsync([lease.WorkItemId], ct);
        // This only permits append-only evidence for a completed, fenced attempt; it never permits changing task state.
        var terminal = work is { ProcessExitConfirmed: true } && work.Status is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled;
        if (IsValid(work, lease, Now) || (terminal && work!.LeaseOwner == lease.RunnerId && work.LeaseToken == lease.LeaseToken && work.Generation == lease.Generation))
            return work!;
        throw StaleLease();
    }

    private async Task<WorkItemRecord> GetValidAsync(OrchestrationDbContext db, LeaseReference lease, CancellationToken ct)
    {
        var work = await db.WorkItems.FindAsync([lease.WorkItemId], ct);
        if (!IsValid(work, lease, Now)) throw StaleLease();
        return work!;
    }
    private static bool IsValid(WorkItemRecord? work, LeaseReference lease, DateTimeOffset now) => work is not null &&
        work.Status is WorkItemStatus.Leased or WorkItemStatus.Running && work.LeaseOwner == lease.RunnerId && work.LeaseToken == lease.LeaseToken &&
        work.Generation == lease.Generation && work.LeaseExpiresAtUtc > now;
    private static DomainException StaleLease() => new("lease_stale", "Work lease is expired or no longer owned by this Runner.", 409);
    private static void ValidateRunnerId(string id) => ConfigurationService.Require(!string.IsNullOrWhiteSpace(id) && id.Length <= 200, "RunnerId is required (max 200 characters).");
    private static async Task TouchRunnerAsync(OrchestrationDbContext db, string id, string? active, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.Runners.FindAsync([id], ct);
        if (row is null) { row = new() { Id = id }; db.Runners.Add(row); }
        row.LastHeartbeatAtUtc = now;
        if (active is not null) row.ActiveWorkJson = active;
    }
    private static LeaseReference Lease(WorkItemRecord row) => new(row.Id, row.LeaseOwner!, row.Generation, row.LeaseToken!.Value);
    private static string? DeliveryTargetKey(WorkItemRecord row)
    {
        if (row.Kind != WorkItemKind.Deliver) return null;
        try
        {
            var dw = JsonData.Read<DeliverWork>(row.PayloadJson);
            return $"{dw.Project.RepositoryType}:{dw.Project.RepositoryUrl.TrimEnd('/')}:{dw.Target.Trim()}";
        }
        catch { return null; }
    }
    internal static WorkItemDto ToDto(WorkItemRecord row) => new(row.Id, row.TaskId, row.Kind, row.Generation, row.Status, row.AvailableAtUtc, row.IdempotencyKey,
        row.RunId, JsonData.Read<System.Text.Json.JsonElement>(row.PayloadJson), row.RetryCount, row.Version);
    private static OperationDto ToOperation(WorkItemRecord row) => new(row.Id, row.Kind, row.Status,
        row.ResultJson is null ? null : JsonData.Read<System.Text.Json.JsonElement>(row.ResultJson), row.LastErrorJson is null ? null : JsonData.Read<ApiError>(row.LastErrorJson));
}
