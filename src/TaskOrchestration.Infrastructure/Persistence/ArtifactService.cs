using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Artifacts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class ArtifactService(DatabaseStore store, StoragePaths paths)
{
    public async Task<ArtifactDto> RegisterAsync(Guid taskId, Guid runId, ArtifactKind kind, int requirementVersion,
        string revision, string name, string contentType, string expectedSha256, long expectedLength,
        Stream content, CancellationToken ct = default)
    {
        var safeName = Path.GetFileName((name ?? "").Trim());
        ConfigurationService.Require(!string.IsNullOrWhiteSpace(safeName) && safeName.Length <= 255, "Artifact name is required.");
        ConfigurationService.Require(expectedLength > 0, "Artifact cannot be empty.");

        var id = Guid.NewGuid();
        var root = Directory.CreateDirectory(paths.Artifacts).FullName;
        var tempPath = Path.Combine(root, $"{id:N}.tmp");
        var finalPath = Path.Combine(root, kind == ArtifactKind.ChangeSet ? $"{id:N}.zip" : $"{id:N}.json");
        var extractDir = Path.Combine(root, id.ToString("N"));
        long total = 0;
        string actualSha;

        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    sha.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await fs.FlushAsync(ct);
            }
            actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            ConfigurationService.Require(total == expectedLength, "Artifact length mismatch.");
            ConfigurationService.Require(string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase), "Artifact SHA256 mismatch.");

            File.Move(tempPath, finalPath, true);
            if (kind == ArtifactKind.ChangeSet)
            {
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                ZipFile.ExtractToDirectory(finalPath, extractDir);
            }
        }
        catch
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            if (File.Exists(finalPath)) File.Delete(finalPath);
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            throw;
        }

        try
        {
            var record = await store.WriteAsync(async db =>
            {
                var run = await db.Runs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == runId && x.TaskId == taskId, ct)
                    ?? throw ConfigurationService.NotFound("Run");
                if (kind == ArtifactKind.Delivery && await db.Artifacts.FirstOrDefaultAsync(a => a.TaskId == taskId && a.RunId == runId &&
                    a.Kind == kind && a.RequirementVersion == requirementVersion && a.Sha256 == actualSha, ct) is { } existing)
                    return existing;
                var row = new ArtifactRecord
                {
                    Id = id,
                    TaskId = run.TaskId,
                    RunId = run.Id,
                    Kind = kind,
                    RequirementVersion = requirementVersion,
                    Revision = revision,
                    Name = safeName,
                    ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim(),
                    Path = finalPath,
                    LengthBytes = total,
                    Sha256 = actualSha,
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                db.Artifacts.Add(row);
                return row;
            }, ct);

            if (record.Id != id) File.Delete(finalPath);

            return new(record.Id, record.TaskId, record.RunId, record.Kind, record.RequirementVersion, record.Revision,
                record.Name, record.ContentType, record.LengthBytes.ToString(CultureInfo.InvariantCulture), record.Sha256, record.CreatedAtUtc);
        }
        catch
        {
            if (File.Exists(finalPath)) File.Delete(finalPath);
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            throw;
        }
    }

    public async Task<TaskChangesDto> GetChangesAsync(Guid taskId, Guid? artifactId, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        if (!await db.Tasks.AnyAsync(x => x.Id == taskId, ct)) throw ConfigurationService.NotFound("Task");

        var artifact = artifactId is { } aid
            ? await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == aid && x.TaskId == taskId && x.Kind == ArtifactKind.ChangeSet, ct)
            : await db.Artifacts.AsNoTracking().Where(x => x.TaskId == taskId && x.Kind == ArtifactKind.ChangeSet)
                .OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);

        if (artifact is null)
            return new(taskId, null, 0, null, [], 0, 0, "尚未收集到代码变更成果。");

        var dir = Path.Combine(paths.Artifacts, artifact.Id.ToString("N"));
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
            return new(taskId, artifact.Id, artifact.RequirementVersion, artifact.Revision, [], 0, 0, "成果清单文件不可用。");

        var manifest = JsonSerializer.Deserialize<ArtifactManifest>(await File.ReadAllTextAsync(manifestPath, ct), JsonData.Options)!;
        return new(taskId, artifact.Id, artifact.RequirementVersion, manifest.BaseRevision,
            manifest.Files.Select(ArtifactPackage.ToFileChangeDto).ToArray(),
            manifest.AddedLines, manifest.DeletedLines, manifest.Summary);
    }

    public async Task<FileDiffDto> GetFileDiffAsync(Guid artifactId, Guid fileId, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var artifact = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == artifactId && x.Kind == ArtifactKind.ChangeSet, ct)
            ?? throw ConfigurationService.NotFound("Artifact");
        var dir = Path.Combine(paths.Artifacts, artifact.Id.ToString("N"));
        try
        {
            return await ArtifactPackage.ReadFileDiffAsync(dir, artifactId, fileId, ct);
        }
        catch (KeyNotFoundException)
        {
            throw ConfigurationService.NotFound("Changed file");
        }
    }

    public async Task<(string FileName, string ContentType, string FilePath)> OpenContentAsync(Guid artifactId, Guid? fileId, string? side, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var artifact = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == artifactId, ct)
            ?? throw ConfigurationService.NotFound("Artifact");

        if (fileId is { } fid)
        {
            ConfigurationService.Require(artifact.Kind == ArtifactKind.ChangeSet, "Only ChangeSet artifacts contain individual files.");
            ConfigurationService.Require(side is "before" or "after", "Specify side=before or side=after.");
            var dir = Path.Combine(paths.Artifacts, artifact.Id.ToString("N"));
            var manifest = JsonSerializer.Deserialize<ArtifactManifest>(await File.ReadAllTextAsync(Path.Combine(dir, "manifest.json"), ct), JsonData.Options)!;
            var entry = manifest.Files.SingleOrDefault(x => x.FileId == fid) ?? throw ConfigurationService.NotFound("Changed file");
            var target = Path.Combine(dir, "files", fid.ToString("N"), side == "before" ? "before.bin" : "after.bin");
            if (!File.Exists(target)) throw ConfigurationService.NotFound("File content");
            return ($"{side}-{Path.GetFileName(entry.Path)}", "application/octet-stream", target);
        }

        if (!File.Exists(artifact.Path)) throw ConfigurationService.NotFound("Artifact file");
        return (artifact.Name, artifact.ContentType, artifact.Path);
    }

    public async Task<TaskValidationDto> GetValidationAsync(Guid taskId, Guid? artifactId, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == taskId, ct)
            ?? throw ConfigurationService.NotFound("Task");
        var project = ConfigurationService.ToDto(await db.Projects.AsNoTracking().SingleAsync(x => x.Id == task.ProjectId, ct));

        var validationArtifacts = await db.Artifacts.AsNoTracking()
            .Where(x => x.TaskId == taskId && x.Kind == ArtifactKind.Validation)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(ct);

        ArtifactRecord? matched = null;
        ValidateResult? parsed = null;
        foreach (var row in validationArtifacts)
        {
            if (!File.Exists(row.Path)) continue;
            var vr = JsonSerializer.Deserialize<ValidateResult>(await File.ReadAllTextAsync(row.Path, ct), JsonData.Options);
            if (vr is null) continue;
            if (artifactId is { } aid && vr.ArtifactId != aid) continue;
            matched = row;
            parsed = vr;
            break;
        }

        if (matched is null || parsed is null)
        {
            var configured = project.ValidationCommands.Length > 0;
            return new(taskId, artifactId, task.RequirementVersion, configured, false,
                configured ? "Pending" : "NotConfigured", [],
                configured ? ["尚未执行自动验证命令。"] : ["项目未配置自动验证命令。"],
                configured ? "等待自动验证执行。" : "项目未配置自动验证命令。");
        }

        var stale = parsed.RequirementVersion != task.RequirementVersion;
        var status = stale ? "Stale"
            : !parsed.Configured ? "NotConfigured"
            : parsed.Passed ? "Passed" : "Failed";
        return new(taskId, parsed.ArtifactId, parsed.RequirementVersion, parsed.Configured, !stale && parsed.Passed,
            status, parsed.Commands, parsed.UnverifiedReasons,
            stale ? $"此验证记录对应旧需求 v{parsed.RequirementVersion}（当前 v{task.RequirementVersion}），已失效。" : parsed.Summary);
    }
}
