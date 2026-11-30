using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class AttachmentService(DatabaseStore store, StoragePaths paths)
{
    public async Task<AttachmentDto> UploadAsync(string fileName, string? contentType, Stream content, CancellationToken ct = default)
    {
        var safeName = Path.GetFileName((fileName ?? "").Trim());
        ConfigurationService.Require(!string.IsNullOrWhiteSpace(safeName) && safeName.Length <= 255, "Attachment file name is required.");
        var id = Guid.NewGuid();
        var directory = Directory.CreateDirectory(paths.Attachments).FullName;
        var temp = Path.Combine(directory, $"{id:N}.tmp");
        var destination = Path.Combine(directory, id.ToString("N"));
        long total = 0;
        string sha256;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > TaskLimits.AttachmentMaxBytes)
                        throw new DomainException("attachment_too_large", $"Attachment exceeds the {TaskLimits.AttachmentMaxBytes / (1024 * 1024)} MiB limit.");
                    sha.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await target.FlushAsync(ct);
            }
            ConfigurationService.Require(total > 0, "Attachment cannot be empty.");
            sha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            File.Move(temp, destination, true);
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
        var type = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();
        try
        {
            var record = await store.WriteAsync(db =>
            {
                var row = new AttachmentRecord
                {
                    Id = id,
                    TaskId = null,
                    Name = safeName,
                    ContentType = type,
                    Path = destination,
                    LengthBytes = total,
                    Sha256 = sha256,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                db.Attachments.Add(row);
                return Task.FromResult(row);
            }, ct);
            return TaskProjection.ToAttachmentDto(record);
        }
        catch
        {
            if (File.Exists(destination)) File.Delete(destination);
            throw;
        }
    }

    public async Task<(AttachmentDto Metadata, string FilePath)> OpenAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var row = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw ConfigurationService.NotFound("Attachment");
        if (!File.Exists(row.Path)) throw ConfigurationService.NotFound("Attachment file");
        return (TaskProjection.ToAttachmentDto(row), row.Path);
    }
}
