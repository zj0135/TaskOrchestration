using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.Endpoints;

public static class ArtifactEndpoints
{
    public static void MapArtifactEndpoints(this WebApplication app)
    {
        app.MapGet(ApiRoutes.ArtifactDiff, (Guid id, Guid fileId, ArtifactService service, CancellationToken ct) =>
            service.GetFileDiffAsync(id, fileId, ct));
        app.MapGet(ApiRoutes.ArtifactContent, async (Guid id, Guid? fileId, string? side, ArtifactService service, CancellationToken ct) =>
        {
            var (name, contentType, path) = await service.OpenContentAsync(id, fileId, side, ct);
            return Results.File(path, contentType, name);
        });
    }
}
