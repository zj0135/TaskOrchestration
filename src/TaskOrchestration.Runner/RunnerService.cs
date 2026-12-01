using System.Collections.Concurrent;
using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Processes;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Runner;

public sealed class RunnerService(RunnerApiClient api, RunnerState state, StoragePaths paths, IEnumerable<IWorkHandler> handlers,
    RunnerConnectionOptions timing, IConfiguration configuration, ILogger<RunnerService> logger) : BackgroundService
{
    private sealed class Active(ClaimedWorkDto claim, CancellationTokenSource stop)
    {
        public ClaimedWorkDto Claim { get; } = claim;
        public CancellationTokenSource Stop { get; } = stop;
        public Task Execution { get; set; } = Task.CompletedTask;
        private long leaseExpiresUtcTicks = claim.LeaseExpiresAtUtc.UtcTicks;
        public DateTimeOffset LeaseExpiresAtUtc
        {
            get => new(Interlocked.Read(ref leaseExpiresUtcTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref leaseExpiresUtcTicks, value.UtcTicks);
        }
        public RunStatus Status { get; set; } = RunStatus.Preparing;
        public ProcessIdentity? Process { get; set; }
        public async Task CancelAsync()
        {
            try { await Stop.CancelAsync(); } catch (ObjectDisposedException) { }
        }
    }
    private readonly ConcurrentDictionary<Guid, Active> active = new();
    private readonly SemaphoreSlim flushGate = new(1);
    private DateTimeOffset? apiUnavailableSinceUtc;
    private bool needsReconcile = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var registered = handlers.ToDictionary(x => x.Kind);
        var maxLocal = configuration.GetValue("Runner:MaxLocalSlots", 16);
        if (maxLocal is < 1 or > 256) throw new InvalidOperationException("Runner:MaxLocalSlots must be 1..256.");
        await RecoverRetainedManifestsAsync(stoppingToken);
        logger.LogInformation("Runner {RunnerId} started with {Slots} local slots and {Manifests} retained manifests.", state.RunnerId, maxLocal, Directory.GetFiles(state.ManifestsDirectory, "*.json").Length);
        using var backgroundStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = HeartbeatLoopAsync(backgroundStop.Token);
        var leaseWatch = WatchLeasesAsync(backgroundStop.Token);
        var lastReachable = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await FlushAsync(stoppingToken);
                    if (needsReconcile || !lastReachable)
                    {
                        await ReconcileWithApiAsync(stoppingToken);
                        needsReconcile = false;
                    }
                    apiUnavailableSinceUtc = null;
                    if (active.Count < maxLocal)
                    {
                        var claimed = await api.PostAsync<ClaimWorkResponse>(ApiRoutes.ClaimWork,
                            new ClaimWorkRequest(state.RunnerId, [.. registered.Keys], maxLocal - active.Count), stoppingToken);
                        foreach (var work in claimed.Items)
                        {
                            var running = new Active(work, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
                            if (!active.TryAdd(work.Work.Id, running)) { running.Stop.Dispose(); continue; }
                            try { await SaveManifestAsync(running); }
                            catch { active.TryRemove(work.Work.Id, out _); running.Stop.Dispose(); throw; }
                            running.Execution = ExecuteWorkAsync(running, registered[work.Work.Kind]);
                        }
                    }
                    if (!lastReachable) logger.LogInformation("API connection available.");
                    lastReachable = true;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or RunnerApiException or IOException)
                {
                    if (lastReachable) logger.LogWarning("API/spool operation failed: {Error}. Work remains persisted.", ex.Message);
                    lastReachable = false;
                    apiUnavailableSinceUtc ??= DateTimeOffset.UtcNow;
                    needsReconcile = true;
                    // Pause any queued/in-flight remote delivery while API is unreachable; local computation continues bounded below.
                    foreach (var delivery in active.Values.Where(x => x.Claim.Work.Kind == WorkItemKind.Deliver))
                        await delivery.CancelAsync();
                }
                var now = DateTimeOffset.UtcNow;
                var outageExceeded = apiUnavailableSinceUtc is { } downSince && now - downSince >= TimeSpan.FromSeconds(timing.LeaseSeconds);
                foreach (var work in active.Values)
                    if (now >= work.LeaseExpiresAtUtc || outageExceeded) await work.CancelAsync();
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await backgroundStop.CancelAsync();
            foreach (var work in active.Values) await work.CancelAsync();
            await Task.WhenAll(active.Values.Select(x => x.Execution));
            try { await Task.WhenAll(heartbeat, leaseWatch); } catch (OperationCanceledException) when (backgroundStop.IsCancellationRequested) { }
            using var finalFlush = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await FlushAsync(finalFlush.Token); }
            catch (Exception ex) { logger.LogWarning("Shutdown retained pending reports: {Error}", ex.Message); }
        }
    }

    private async Task WatchLeasesAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct))
            foreach (var work in active.Values)
                if (DateTimeOffset.UtcNow >= work.LeaseExpiresAtUtc) await work.CancelAsync();
    }

    private async Task ExecuteWorkAsync(Active running, IWorkHandler handler)
    {
        var work = running.Claim;
        HandlerResult result;
        try
        {
            var control = await api.ControlAsync(work.Lease, running.Stop.Token);
            if (!control.LeaseValid || control.CancellationRequested) await running.CancelAsync();
            running.Stop.CancelAfter(TimeSpan.FromMinutes(work.SettingsSnapshot.RunTimeoutMinutes));
            running.Stop.Token.ThrowIfCancellationRequested();
            await state.AppendEventAsync(Event(work, "runner.work_started", new { work.Work.Kind }));
            running.Status = RunStatus.Running;
            result = await handler.ExecuteAsync(work, async process => { running.Process = process; await SaveManifestAsync(running); }, running.Stop.Token);
        }
        catch (OperationCanceledException)
        { result = new(WorkItemStatus.Cancelled, JsonSerializer.SerializeToElement(new { }), null, running.Process is null); }
        catch (Exception ex)
        { result = new(WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }), new("about:blank", "runner_failed", 500, "runner_failed", ex.Message, work.Work.Id.ToString()), running.Process is null); }
        running.Status = result.ProcessExitConfirmed ? RunStatus.Finished : RunStatus.Interrupted;
        try
        {
            await SaveManifestAsync(running);
            await state.AppendEventAsync(Event(work, "runner.work_finished", new { result.Status, result.ProcessExitConfirmed }));
            await state.SaveCompletionAsync(new(work.Lease, Guid.NewGuid(), result.Status, result.Result, result.Error, result.ProcessExitConfirmed));
        }
        catch (Exception ex) { logger.LogCritical(ex, "Unable to persist completion for {WorkId}; retained manifest requires reconciliation.", work.Work.Id); }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(timing.HeartbeatSeconds));
        do
        {
            try
            {
                var reports = active.Values.Select(x => new ActiveWorkDto(x.Claim.Lease, x.Status, x.Process?.ProcessId, x.Process?.StartedAtUtc)).ToArray();
                var response = await api.PostAsync<RunnerHeartbeatResponse>(ApiRoutes.Heartbeat, new RunnerHeartbeatRequest(state.RunnerId, reports, DateTimeOffset.UtcNow), ct);
                foreach (var renewal in response.Leases)
                    if (active.TryGetValue(renewal.Lease.WorkItemId, out var running))
                    {
                        if (!renewal.Accepted) await running.CancelAsync();
                        else running.LeaseExpiresAtUtc = renewal.ExpiresAtUtc!.Value;
                    }
                foreach (var running in active.Values.Where(x => !x.Execution.IsCompleted))
                {
                    var control = await api.ControlAsync(running.Claim.Lease, ct);
                    if (!control.LeaseValid || control.CancellationRequested) await running.CancelAsync();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or RunnerApiException or IOException)
            {
                logger.LogDebug("Heartbeat unavailable: {Error}", ex.Message);
                foreach (var running in active.Values)
                    if (DateTimeOffset.UtcNow >= running.LeaseExpiresAtUtc) await running.CancelAsync();
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        await flushGate.WaitAsync(ct);
        try
        {
            // Completion is independent of event delivery. The API accepts late events for the same confirmed terminal lease.
            foreach (var file in Directory.EnumerateFiles(state.CompletionsDirectory, "*.json"))
            {
                var item = await state.ReadAsync<CompleteWorkRequest>(file, ct);
                if (active.TryGetValue(item.Lease.WorkItemId, out var writing) && !writing.Execution.IsCompleted) continue;
                try
                {
                    var response = await api.PostAsync<CompletionResponse>($"/api/runner/work/{item.Lease.WorkItemId}/complete", item, ct);
                    File.Delete(file);
                    if (response.Status != WorkItemStatus.Reconciling) state.RemoveManifest(item.Lease.WorkItemId);
                    else needsReconcile = true;
                    if (active.TryRemove(item.Lease.WorkItemId, out var running)) { await running.Execution; running.Stop.Dispose(); }
                    logger.LogInformation("Work {WorkId} reported as {Status}.", response.WorkItemId, response.Status);
                }
                catch (RunnerApiException ex) when (ex.Status == 409)
                {
                    state.Reject(file);
                    needsReconcile = true;
                    if (active.TryRemove(item.Lease.WorkItemId, out var running)) { await running.CancelAsync(); await running.Execution; running.Stop.Dispose(); }
                    logger.LogWarning("Completion retained for reconciliation: {WorkId}, {Code}.", item.Lease.WorkItemId, ex.Code);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException or RunnerApiException)
                { logger.LogDebug("Completion deferred for {WorkId}: {Error}", item.Lease.WorkItemId, ex.Message); }
            }
            await FlushDeliveryReportsAsync(ct);
            await FlushEventsAsync(ct);
        }
        finally { flushGate.Release(); }
    }
    private async Task FlushEventsAsync(CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(state.EventsDirectory, "*.json"))
        {
            RunnerEventDto item;
            try { item = await state.ReadAsync<RunnerEventDto>(file, ct); }
            catch (JsonException) { state.Reject(file); continue; }
            try
            {
                var ack = await api.PostAsync<ReportEventsResponse>(ApiRoutes.ReportEvents, new ReportEventsRequest([item]), ct);
                if (ack.AcknowledgedSourceEventIds.Contains(item.SourceEventId)) File.Delete(file);
                else throw new IOException("API did not acknowledge the event.");
            }
            catch (RunnerApiException ex) when (ex.Status == 409)
            { state.Reject(file); logger.LogWarning("Retained rejected event {EventId}: {Code}", item.SourceEventId, ex.Code); }
            // A rejected payload/identity (400) or any other non-retryable 4xx can never succeed on retry.
            // Quarantine it instead of blocking every later event and the completion loop behind it.
            catch (RunnerApiException ex) when (ex.Status is >= 400 and < 500 && ex.Status is not (408 or 429))
            { state.Reject(file); logger.LogWarning("Rejected invalid event {EventId}: {Status} {Code}", item.SourceEventId, ex.Status, ex.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException or RunnerApiException)
            { logger.LogDebug("Event {EventId} deferred: {Error}", item.SourceEventId, ex.Message); }
        }
    }
    private async Task FlushDeliveryReportsAsync(CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(state.DeliveryReportsDirectory, "*.json"))
        {
            var pending = await state.ReadAsync<PendingDeliveryReport>(file, ct);
            if (active.TryGetValue(pending.Lease.WorkItemId, out var running) &&
                (!running.Execution.IsCompleted || !File.Exists(Path.Combine(state.CompletionsDirectory, $"{pending.Lease.WorkItemId}.json")))) continue;
            try
            {
                await ValidationRunner.UploadJsonArtifactAsync(api, pending.Lease, paths, pending.TaskId, pending.RunId,
                    ArtifactKind.Delivery, pending.RequirementVersion, pending.Result.Revision ?? pending.BaseRevision,
                    $"delivery-v{pending.RequirementVersion}.json", pending.Result, ct);
                File.Delete(file);
            }
            catch (RunnerApiException ex) when (ex.Status == 409)
            { state.Reject(file); logger.LogWarning("Delivery evidence retained for reconciliation: {Error}", ex.Message); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException or RunnerApiException)
            { logger.LogDebug("Delivery evidence deferred: {Error}", ex.Message); }
        }
    }
    private Task SaveManifestAsync(Active running) => state.SaveManifestAsync(new(
        running.Claim, running.Status, running.Process, DateTimeOffset.UtcNow,
        RunnerState.WorkspaceGenerationFor(running.Claim), running.Status is RunStatus.Finished or RunStatus.Cancelled));

    private async Task RecoverRetainedManifestsAsync(CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(state.ManifestsDirectory, "*.json"))
        {
            WorkManifest manifest;
            try { manifest = await state.ReadAsync<WorkManifest>(file, ct); }
            catch (Exception ex) { logger.LogWarning("Corrupt manifest {File}: {Error}", Path.GetFileName(file), ex.Message); continue; }

            var completionFile = Path.Combine(state.CompletionsDirectory, $"{manifest.Work.Work.Id}.json");
            if (File.Exists(completionFile)) continue;

            var alive = WindowsProcessHost.IsProcessAlive(manifest.Process);
            var exitConfirmed = !alive;
            if (alive)
            {
                var grace = TimeSpan.FromSeconds(Math.Max(5, manifest.Work.SettingsSnapshot.CancellationGraceSeconds));
                exitConfirmed = await WindowsProcessHost.TryTerminateProcessTreeAsync(manifest.Process, grace, ct);
            }

            if (exitConfirmed && manifest.Work.Work.TaskId is { } tid && manifest.Work.Work.RunId is { } rid)
                await TryReleaseLocalWorkspaceMetadataAsync(tid, rid, RunnerState.WorkspaceGenerationFor(manifest.Work), ct);

            var deliveryFile = state.DeliveryReportPath(manifest.Work.Work.Id);
            if (exitConfirmed && File.Exists(deliveryFile))
            {
                var delivery = await state.ReadAsync<PendingDeliveryReport>(deliveryFile, ct);
                await state.SaveCompletionAsync(new(manifest.Work.Lease, Guid.NewGuid(), WorkItemStatus.Succeeded,
                    JsonSerializer.SerializeToElement(delivery.Result, ContractJson.Create()), null, true), ct);
            }

            await state.AppendEventAsync(Event(manifest.Work, "runner.crashed_reconciled",
                new { workItemId = manifest.Work.Work.Id, exitConfirmed, previousPid = manifest.Process?.ProcessId }), ct);
            await state.SaveManifestAsync(manifest with
            {
                Status = RunStatus.Interrupted,
                ProcessExitConfirmed = exitConfirmed,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, ct);
        }
    }

    private async Task TryReleaseLocalWorkspaceMetadataAsync(Guid taskId, Guid runId, int generation, CancellationToken ct)
    {
        var metadata = Path.Combine(paths.Workspaces, taskId.ToString("N"), $"g{generation}", "workspace.json");
        if (!File.Exists(metadata)) return;
        try
        {
            var local = await state.ReadAsync<WorkspaceManifest>(metadata, ct);
            if (local.OwningRunId == runId)
                await WorkspaceManager.WriteAtomicAsync(metadata, local with { OwningRunId = null, UpdatedAtUtc = DateTimeOffset.UtcNow }, ct);
        }
        catch (Exception ex) { logger.LogWarning("Could not update local workspace metadata {Path}: {Error}", metadata, ex.Message); }
    }

    private async Task ReconcileWithApiAsync(CancellationToken ct)
    {
        var reports = new List<RunnerManifestReportDto>();
        var filesByWorkId = new Dictionary<Guid, string>();
        foreach (var file in Directory.EnumerateFiles(state.ManifestsDirectory, "*.json"))
        {
            try
            {
                var manifest = await state.ReadAsync<WorkManifest>(file, ct);
                var alive = WindowsProcessHost.IsProcessAlive(manifest.Process);
                var confirmed = manifest.ProcessExitConfirmed || (!alive && manifest.Status == RunStatus.Interrupted);
                filesByWorkId[manifest.Work.Work.Id] = file;
                reports.Add(new(manifest.Work.Lease, manifest.Status, manifest.Work.Work.TaskId, manifest.Work.Work.RunId,
                    RunnerState.WorkspaceGenerationFor(manifest.Work),
                    confirmed, alive, manifest.UpdatedAtUtc));
            }
            catch { }
        }
        if (reports.Count == 0) return;

        var res = await api.ReconcileAsync(new(state.RunnerId, [.. reports]), ct);
        foreach (var decision in res.Decisions)
        {
            if (decision.KeepRunning)
            {
                if (active.TryGetValue(decision.WorkItemId, out var live))
                {
                    if (decision.LeaseExpiresAtUtc is { } exp) live.LeaseExpiresAtUtc = exp;
                    if (decision.CancelWork) await live.CancelAsync();
                }
                continue;
            }

            if (active.TryGetValue(decision.WorkItemId, out var stale))
            {
                await stale.CancelAsync();
            }
            else if (filesByWorkId.TryGetValue(decision.WorkItemId, out var file) && File.Exists(file))
            {
                var manifest = await state.ReadAsync<WorkManifest>(file, ct);
                if (!WindowsProcessHost.IsProcessAlive(manifest.Process))
                    state.RemoveManifest(decision.WorkItemId);
            }
        }
    }

    private static RunnerEventDto Event(ClaimedWorkDto work, string type, object payload) => new(Guid.NewGuid(), work.Lease, work.Work.TaskId, work.Work.RunId, type,
        JsonSerializer.SerializeToElement(payload, ContractJson.Create()), false, DateTimeOffset.UtcNow);
}
