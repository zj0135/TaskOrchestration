using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Api.Endpoints;

public static class RunnerEndpoints
{
    public static void MapRunnerEndpoints(this WebApplication app)
    {
        app.MapPost(ApiRoutes.ClaimWork, (ClaimWorkRequest request, WorkQueue queue, CancellationToken ct) => queue.ClaimAsync(request, ct));
        app.MapPost(ApiRoutes.Heartbeat, (RunnerHeartbeatRequest request, WorkQueue queue, CancellationToken ct) => queue.HeartbeatAsync(request, ct));
        app.MapPost(ApiRoutes.ReportEvents, (ReportEventsRequest request, WorkQueue queue, CancellationToken ct) => queue.ReportEventsAsync(request, ct));
        app.MapGet(ApiRoutes.WorkControl, (Guid id, string runnerId, int generation, Guid leaseToken, WorkQueue queue, CancellationToken ct) => queue.ControlAsync(new(id, runnerId, generation, leaseToken), ct));
        app.MapPost(ApiRoutes.CompleteWork, (Guid id, CompleteWorkRequest request, WorkQueue queue, CancellationToken ct) =>
        {
            if (id != request.Lease.WorkItemId) throw new DomainException("validation_failed", "Route and work id must match.");
            return queue.CompleteAsync(request, ct);
        });
        app.MapPost(ApiRoutes.AcknowledgeInput, async (Guid id, AcknowledgeInputRequest request, WorkQueue queue, CancellationToken ct) =>
        {
            if (id != request.Lease.WorkItemId) throw new DomainException("validation_failed", "Route and work id must match.");
            await queue.AcknowledgeInputAsync(request, ct);
            return Results.NoContent();
        });
        app.MapPost(ApiRoutes.ReserveWorkspace, async (ReserveWorkspaceRequest request, WorkQueue queue, WorkspaceRegistry registry, CancellationToken ct) =>
        {
            await queue.EnsureValidLeaseAsync(request.Lease, ct);
            var row = await registry.ReserveAsync(new(request.TaskId, request.RunId, request.Generation, request.Project, request.Branch, request.BaseRevision, request.Context), ct);
            return new WorkspaceReservationDto(row.Id, row.Generation, row.Path, row.State);
        });
        app.MapPost(ApiRoutes.PreparedWorkspace, async (Guid id, ReportWorkspacePreparedRequest request, WorkQueue queue, WorkspaceRegistry registry, CancellationToken ct) =>
        {
            await queue.EnsureValidLeaseAsync(request.Lease, ct);
            var checkout = new RepositoryCheckout(request.Checkout.Branch, request.Checkout.Revision, request.Checkout.TaskBranch,
                request.Checkout.Dependencies.Select(d => new RepositoryDependency(d.Path, d.Location, d.Revision)).ToArray());
            await registry.ReportPreparedAsync(id, new(request.TaskId, request.OwningRunId, request.Generation, request.ProjectVersion,
                request.BaseRevision, request.Branch, request.State, checkout, request.UpdatedAtUtc), ct);
            return Results.NoContent();
        });
        app.MapPost(ApiRoutes.ReleaseWorkspace, async (Guid id, ReleaseWorkspaceRequest request, WorkQueue queue, WorkspaceRegistry registry, CancellationToken ct) =>
        {
            await queue.EnsureValidLeaseAsync(request.Lease, ct);
            await registry.ReleaseAsync(id, request.RunId, request.ProcessExitConfirmed, ct);
            return Results.NoContent();
        });
        app.MapPost(ApiRoutes.UpdateRunState, async (Guid id, UpdateRunStateRequest request, WorkQueue queue, CancellationToken ct) =>
        {
            await queue.UpdateRunStateAsync(id, request, ct);
            return Results.NoContent();
        });
        app.MapGet(ApiRoutes.RunnerAttachmentContent, async (Guid id, AttachmentService attachments, CancellationToken ct) =>
        {
            var (metadata, path) = await attachments.OpenAsync(id, ct);
            return Results.File(path, metadata.ContentType, metadata.Name);
        });
        app.MapGet(ApiRoutes.RunnerArtifactContent, async (Guid id, ArtifactService artifacts, CancellationToken ct) =>
        {
            var (name, contentType, path) = await artifacts.OpenContentAsync(id, null, null, ct);
            return Results.File(path, contentType, name);
        });
        app.MapPost(ApiRoutes.ReconcileRunner, (ReconcileRunnerRequest request, WorkQueue queue, CancellationToken ct) =>
            queue.ReconcileRunnerAsync(request, ct));
        app.MapPost(ApiRoutes.RegisterArtifact, async (HttpRequest request, WorkQueue queue, ArtifactService artifacts, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) throw new DomainException("validation_failed", "Multipart form data is required.");
            var form = await request.ReadFormAsync(ct);
            var lease = System.Text.Json.JsonSerializer.Deserialize<LeaseReference>(form["lease"].ToString(), JsonData.Options)
                ?? throw new DomainException("validation_failed", "Missing lease.");
            var taskId = Guid.Parse(form["taskId"].ToString());
            var runId = Guid.Parse(form["runId"].ToString());
            var kind = Enum.Parse<ArtifactKind>(form["kind"].ToString());
            await queue.EnsureArtifactOwnerAsync(lease, taskId, runId, kind, ct);
            var reqVer = int.Parse(form["requirementVersion"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var revision = form["revision"].ToString();
            var name = form["name"].ToString();
            var contentType = form["contentType"].ToString();
            var sha256 = form["sha256"].ToString();
            var lengthBytes = long.Parse(form["lengthBytes"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault()
                ?? throw new DomainException("validation_failed", "Missing artifact file.");
            await using var stream = file.OpenReadStream();
            return await artifacts.RegisterAsync(taskId, runId, kind, reqVer, revision, name, contentType, sha256, lengthBytes, stream, ct);
        }).DisableAntiforgery();
    }
}
