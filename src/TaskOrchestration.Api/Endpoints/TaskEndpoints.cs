using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Api.Endpoints;

public static class TaskEndpoints
{
    public static void MapTaskEndpoints(this WebApplication app)
    {
        app.MapGet(ApiRoutes.TaskLimits, () => TaskService.GetLimits());
        app.MapGet(ApiRoutes.Tasks, (string? search, Guid? projectId, RepositoryType? repositoryType, TaskStatus? status,
            int? page, int? pageSize, TaskService service, CancellationToken ct) =>
            service.ListAsync(search, projectId, repositoryType, status, page ?? 1, pageSize ?? 30, ct));
        app.MapGet(ApiRoutes.Board, (string? search, Guid? projectId, RepositoryType? repositoryType, TaskStatus? status,
            int? limit, TaskService service, CancellationToken ct) =>
            service.GetBoardAsync(search, projectId, repositoryType, status, limit ?? 50, ct));
        app.MapPost(ApiRoutes.Tasks, async (CreateTaskRequest request, TaskService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(request, ct);
            return Results.Created($"/api/tasks/{created.Id}", created);
        });
        app.MapGet(ApiRoutes.Task, (Guid id, TaskService service, CancellationToken ct) => service.GetDetailAsync(id, ct));
        app.MapPost(ApiRoutes.Inputs, (Guid id, TaskInputRequest request, TaskService service, CancellationToken ct) =>
            service.AddInputAsync(id, request, ct));
        app.MapPost(ApiRoutes.Cancel, (Guid id, TaskMutationRequest request, TaskService service, CancellationToken ct) =>
            service.CancelAsync(id, request, ct));
        app.MapPost(ApiRoutes.Retry, (Guid id, TaskMutationRequest request, TaskService service, CancellationToken ct) =>
            service.RetryAsync(id, request, ct));
        app.MapPost(ApiRoutes.Deliver, (Guid id, DeliverTaskRequest request, TaskService service, CancellationToken ct) =>
            service.DeliverAsync(id, request, ct));
        app.MapPost(ApiRoutes.VerifyDelivery, (Guid id, TaskMutationRequest request, TaskService service, CancellationToken ct) =>
            service.VerifyDeliveryAsync(id, request, ct));
        app.MapPost(ApiRoutes.ContinueTask, (Guid id, ContinueTaskRequest request, TaskService service, CancellationToken ct) =>
            service.ContinueAsync(id, request, ct));
        app.MapGet(ApiRoutes.Events, (Guid id, string? after, int? limit, TaskService service, CancellationToken ct) =>
            service.GetEventsAsync(id, after, limit ?? 200, ct));
        app.MapGet(ApiRoutes.Runs, (Guid id, TaskService service, CancellationToken ct) => service.GetRunsAsync(id, ct));
        app.MapGet(ApiRoutes.Artifacts, (Guid id, TaskService service, CancellationToken ct) => service.GetArtifactsAsync(id, ct));
        app.MapGet(ApiRoutes.Changes, (Guid id, Guid? artifactId, TaskService service, CancellationToken ct) =>
            service.GetChangesAsync(id, artifactId, ct));
        app.MapGet(ApiRoutes.Validation, (Guid id, Guid? artifactId, TaskService service, CancellationToken ct) =>
            service.GetValidationAsync(id, artifactId, ct));
    }
}
