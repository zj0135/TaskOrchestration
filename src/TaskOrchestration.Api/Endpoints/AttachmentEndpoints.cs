using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.Endpoints;

public static class AttachmentEndpoints
{
    public static void MapAttachmentEndpoints(this WebApplication app)
    {
        app.MapPost(ApiRoutes.Attachments, async (HttpRequest request, AttachmentService service, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                throw new DomainException("validation_failed", "Multipart form data is required.");
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault()
                ?? throw new DomainException("validation_failed", "Please attach a file.");
            await using var stream = file.OpenReadStream();
            var dto = await service.UploadAsync(file.FileName, file.ContentType, stream, ct);
            return Results.Created($"/api/attachments/{dto.Id}/content", dto);
        }).DisableAntiforgery();

        app.MapGet(ApiRoutes.AttachmentContent, async (Guid id, AttachmentService service, CancellationToken ct) =>
        {
            var (metadata, path) = await service.OpenAsync(id, ct);
            return Results.File(path, metadata.ContentType, metadata.Name);
        });
    }
}
