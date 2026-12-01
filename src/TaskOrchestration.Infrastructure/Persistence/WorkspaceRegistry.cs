using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Infrastructure.Persistence;

// API-side bookkeeping. Runner preparation reports will call this from the M3 execution lifecycle.
public sealed class WorkspaceRegistry(DatabaseStore store, StoragePaths paths)
{
    public Task<WorkspaceRecord> ReserveAsync(WorkspaceRequest request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var run = await db.Runs.FindAsync([request.RunId], ct) ?? throw ConfigurationService.NotFound("Run");
        var task = await db.Tasks.FindAsync([request.TaskId], ct) ?? throw ConfigurationService.NotFound("Task");
        ConfigurationService.Require(run.TaskId == request.TaskId && task.ProjectId == request.Project.Id && request.Generation > 0 &&
            !string.IsNullOrWhiteSpace(request.BaseRevision) && request.Branch.RepositoryType == request.Project.RepositoryType, "Workspace must match its run, task and repository snapshot.");
        var existing = await db.Workspaces.SingleOrDefaultAsync(x => x.TaskId == request.TaskId && x.Generation == request.Generation, ct);
        if (existing is not null)
        {
            if (existing.CleanupStatus is Core.Contracts.WorkspaceCleanupStatus.PendingCleanup or Core.Contracts.WorkspaceCleanupStatus.Cleaned)
                throw new DomainException("workspace_reclaimed", "Workspace is being cleaned or has been removed; use a new generation.", 409);
            if (existing.OwningRunId is { } owner && owner != request.RunId) throw new DomainException("workspace_in_use", "Workspace is owned by another run.", 409);
            ConfigurationService.Require(existing.BaseRevision == request.BaseRevision && existing.RepositoryReferenceJson == JsonData.Write(request.Branch), "Workspace base reference cannot change.");
            existing.OwningRunId = request.RunId;
            run.WorkspaceId = existing.Id;
            return existing;
        }
        var workspace = new WorkspaceRecord
        {
            Id = Guid.NewGuid(), TaskId = request.TaskId, Generation = request.Generation, RepositoryType = request.Branch.RepositoryType,
            Path = Path.Combine(paths.Workspaces, request.TaskId.ToString("N"), $"g{request.Generation}", "code"),
            RepositoryReferenceJson = JsonData.Write(request.Branch), BaseRevision = request.BaseRevision, OwningRunId = request.RunId, CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.Workspaces.Add(workspace); run.WorkspaceId = workspace.Id; run.BaseRevision = request.BaseRevision;
        return workspace;
    }, ct);

    public Task<bool> ReportPreparedAsync(Guid workspaceId, WorkspaceManifest manifest, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var row = await db.Workspaces.FindAsync([workspaceId], ct) ?? throw ConfigurationService.NotFound("Workspace");
        if (row.OwningRunId is null || row.OwningRunId != manifest.OwningRunId) throw new DomainException("workspace_owner_stale", "Workspace owner has changed.", 409);
        ConfigurationService.Require(row.TaskId == manifest.TaskId && row.Generation == manifest.Generation && row.BaseRevision == manifest.BaseRevision &&
            manifest.State == "Ready" && manifest.Checkout is not null && row.RepositoryReferenceJson == JsonData.Write(manifest.Branch), "Prepared workspace does not match its reservation.");
        row.State = "Ready";
        db.Events.Add(new() { SourceEventId = Guid.NewGuid(), TaskId = row.TaskId, RunId = row.OwningRunId, Type = "workspace.ready", PayloadJson = JsonData.Write(manifest), CreatedAtUtc = DateTimeOffset.UtcNow });
        return true;
    }, ct);

    public Task<bool> ReleaseAsync(Guid workspaceId, Guid runId, bool processExitConfirmed, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        ConfigurationService.Require(processExitConfirmed, "Workspace release requires confirmed process exit.");
        var row = await db.Workspaces.FindAsync([workspaceId], ct) ?? throw ConfigurationService.NotFound("Workspace");
        if (row.OwningRunId != runId) throw new DomainException("workspace_owner_stale", "Workspace owner has changed.", 409);
        row.OwningRunId = null;
        return true;
    }, ct);
}
