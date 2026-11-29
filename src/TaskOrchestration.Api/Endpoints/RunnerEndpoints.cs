using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;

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
    }
}
