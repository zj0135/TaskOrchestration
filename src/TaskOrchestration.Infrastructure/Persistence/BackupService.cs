using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed record BackupManifest(
    DateTimeOffset CreatedAtUtc,
    string SourceRoot,
    string DatabaseSha256,
    int ProjectCount,
    int TaskCount,
    int RunCount,
    long EventCount,
    int ArtifactCount,
    int AttachmentCount,
    int RetainedWorkspaceCount,
    string[] RetainedWorkspaceIds);

public sealed record DataVerificationResult(
    bool Passed,
    string IntegrityCheck,
    int ProjectCount,
    int TaskCount,
    int RunCount,
    long EventCount,
    int ArtifactCount,
    int AttachmentCount,
    string[] Errors);

public static class BackupService
{
    private static readonly JsonSerializerOptions Json = ContractJson.Create();

    public static async Task<BackupManifest> CreateBackupAsync(string sourceRoot, string backupDirectory, CancellationToken ct = default)
    {
        var srcRootFull = Path.GetFullPath(sourceRoot);
        var srcPaths = StoragePaths.Create(srcRootFull, srcRootFull);
        if (!File.Exists(srcPaths.Database))
            throw new FileNotFoundException($"Source database not found at '{srcPaths.Database}'.", srcPaths.Database);

        Directory.CreateDirectory(backupDirectory);
        var backupDbDir = Directory.CreateDirectory(Path.Combine(backupDirectory, "db")).FullName;
        var backupDbPath = Path.Combine(backupDbDir, Path.GetFileName(srcPaths.Database));
        if (File.Exists(backupDbPath)) File.Delete(backupDbPath);

        // Online SQLite Backup API produces a consistent snapshot even with WAL active.
        var srcCs = new SqliteConnectionStringBuilder { DataSource = srcPaths.Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var dstCs = new SqliteConnectionStringBuilder { DataSource = backupDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        await using (var srcConn = new SqliteConnection(srcCs))
        await using (var dstConn = new SqliteConnection(dstCs))
        {
            await srcConn.OpenAsync(ct);
            await dstConn.OpenAsync(ct);
            srcConn.BackupDatabase(dstConn);
        }

        CopyDirectoryContents(srcPaths.Attachments, Path.Combine(backupDirectory, "attachments"), skipLockFiles: false, ct);
        CopyDirectoryContents(srcPaths.Artifacts, Path.Combine(backupDirectory, "artifacts"), skipLockFiles: false, ct);

        // Query consistent counts from the backed-up SQLite snapshot (never from live in-flight writes).
        var backupDbOptions = new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = backupDbPath, ForeignKeys = true, Pooling = false }.ToString())
            .Options;

        int projects, tasks, runs, artifacts, attachments;
        long events;
        WorkspaceRecord[] retainedWorkspaces;
        await using (var db = new OrchestrationDbContext(backupDbOptions))
        {
            projects = await db.Projects.CountAsync(ct);
            tasks = await db.Tasks.CountAsync(ct);
            runs = await db.Runs.CountAsync(ct);
            events = await db.Events.LongCountAsync(ct);
            artifacts = await db.Artifacts.CountAsync(ct);
            attachments = await db.Attachments.CountAsync(ct);
            retainedWorkspaces = await db.Workspaces
                .Where(w => w.CleanupStatus != WorkspaceCleanupStatus.Cleaned)
                .AsNoTracking().ToArrayAsync(ct);
        }

        var wsBackupRoot = Directory.CreateDirectory(Path.Combine(backupDirectory, "workspaces")).FullName;
        var retainedIds = new List<string>();
        foreach (var ws in retainedWorkspaces)
        {
            var genFolder = Path.Combine(srcPaths.Workspaces, ws.TaskId.ToString("N"), $"g{ws.Generation}");
            if (Directory.Exists(genFolder))
            {
                var rel = Path.GetRelativePath(srcPaths.Workspaces, genFolder);
                CopyDirectoryContents(genFolder, Path.Combine(wsBackupRoot, rel), skipLockFiles: true, ct);
                retainedIds.Add($"{ws.TaskId:N}/g{ws.Generation}");
            }
        }

        var dbSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(backupDbPath, ct))).ToLowerInvariant();
        var manifest = new BackupManifest(DateTimeOffset.UtcNow, srcRootFull, dbSha, projects, tasks, runs, events, artifacts,
            attachments, retainedIds.Count, [.. retainedIds.Distinct()]);
        await File.WriteAllTextAsync(Path.Combine(backupDirectory, "backup-manifest.json"),
            JsonSerializer.Serialize(manifest, Json), new UTF8Encoding(false), ct);
        return manifest;
    }

    public static async Task<DataVerificationResult> RestoreBackupAsync(string backupDirectory, string targetDataRoot,
        bool overwrite = false, CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(backupDirectory, "backup-manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Backup manifest not found.", manifestPath);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(manifestPath, ct), Json)
            ?? throw new InvalidDataException("Invalid backup manifest.");

        var backupDbPath = Path.Combine(backupDirectory, "db", "task-orchestration.db");
        if (!File.Exists(backupDbPath))
            throw new FileNotFoundException("Backup SQLite database not found.", backupDbPath);
        var actualDbSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(backupDbPath, ct))).ToLowerInvariant();
        if (!string.Equals(actualDbSha, manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup database SHA-256 verification failed.");

        var targetRootFull = Path.GetFullPath(targetDataRoot);
        var targetPaths = StoragePaths.Create(targetRootFull, targetRootFull);
        if (File.Exists(targetPaths.Database) && !overwrite)
            throw new IOException($"Target database '{targetPaths.Database}' already exists. Pass --overwrite to replace.");

        Directory.CreateDirectory(Path.GetDirectoryName(targetPaths.Database)!);
        var dstCs = new SqliteConnectionStringBuilder { DataSource = targetPaths.Database, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        var srcCs = new SqliteConnectionStringBuilder { DataSource = backupDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        await using (var srcConn = new SqliteConnection(srcCs))
        await using (var dstConn = new SqliteConnection(dstCs))
        {
            await srcConn.OpenAsync(ct);
            await dstConn.OpenAsync(ct);
            srcConn.BackupDatabase(dstConn);
        }

        CopyDirectoryContents(Path.Combine(backupDirectory, "attachments"), targetPaths.Attachments, skipLockFiles: false, ct);
        CopyDirectoryContents(Path.Combine(backupDirectory, "artifacts"), targetPaths.Artifacts, skipLockFiles: false, ct);
        CopyDirectoryContents(Path.Combine(backupDirectory, "workspaces"), targetPaths.Workspaces, skipLockFiles: true, ct);

        // Rebase absolute stored paths when restoring to another data root so file downloads and inspection work seamlessly.
        var srcPaths = StoragePaths.Create(manifest.SourceRoot, manifest.SourceRoot);
        var targetDbOptions = new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = targetPaths.Database, ForeignKeys = true, Pooling = false }.ToString())
            .Options;
        await using (var db = new OrchestrationDbContext(targetDbOptions))
        {
            foreach (var att in await db.Attachments.ToListAsync(ct))
                att.Path = RebasePath(att.Path, srcPaths.Attachments, targetPaths.Attachments);
            foreach (var art in await db.Artifacts.ToListAsync(ct))
                art.Path = RebasePath(art.Path, srcPaths.Artifacts, targetPaths.Artifacts);
            foreach (var ws in await db.Workspaces.ToListAsync(ct))
                ws.Path = RebasePath(ws.Path, srcPaths.Workspaces, targetPaths.Workspaces);
            await db.SaveChangesAsync(ct);
        }

        return await VerifyDataDirectoryAsync(targetRootFull, manifest, ct);
    }

    public static async Task<DataVerificationResult> VerifyDataDirectoryAsync(string dataRoot, BackupManifest? expected = null, CancellationToken ct = default)
    {
        var fullRoot = Path.GetFullPath(dataRoot);
        var paths = StoragePaths.Create(fullRoot, fullRoot);
        var errors = new List<string>();
        if (!File.Exists(paths.Database))
            return new(false, "missing_database", 0, 0, 0, 0, 0, 0, [$"Missing database at '{paths.Database}'."]);

        var cs = new SqliteConnectionStringBuilder { DataSource = paths.Database, Mode = SqliteOpenMode.ReadOnly, ForeignKeys = true, Pooling = false }.ToString();
        var integrity = "";
        await using (var conn = new SqliteConnection(cs))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            integrity = (await cmd.ExecuteScalarAsync(ct))?.ToString() ?? "";
        }
        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            errors.Add($"SQLite PRAGMA integrity_check returned '{integrity}'.");

        var dbOptions = new DbContextOptionsBuilder<OrchestrationDbContext>().UseSqlite(cs).Options;
        int projects, tasks, runs, artifacts, attachments;
        long events;
        await using (var db = new OrchestrationDbContext(dbOptions))
        {
            projects = await db.Projects.CountAsync(ct);
            tasks = await db.Tasks.CountAsync(ct);
            runs = await db.Runs.CountAsync(ct);
            events = await db.Events.LongCountAsync(ct);

            var attRows = await db.Attachments.AsNoTracking().ToListAsync(ct);
            attachments = attRows.Count;
            foreach (var att in attRows)
            {
                if (!File.Exists(att.Path)) errors.Add($"Missing attachment file '{att.Path}' ({att.Id}).");
            }

            var artRows = await db.Artifacts.AsNoTracking().ToListAsync(ct);
            artifacts = artRows.Count;
            foreach (var art in artRows)
            {
                if (!File.Exists(art.Path))
                {
                    errors.Add($"Missing artifact file '{art.Path}' ({art.Id}).");
                }
                else if (!string.IsNullOrWhiteSpace(art.Sha256))
                {
                    var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(art.Path, ct))).ToLowerInvariant();
                    if (!string.Equals(sha, art.Sha256, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"Artifact SHA-256 mismatch for '{art.Id}'.");
                }
            }
        }

        if (expected is not null)
        {
            if (projects != expected.ProjectCount) errors.Add($"Project count mismatch: expected {expected.ProjectCount}, actual {projects}.");
            if (tasks != expected.TaskCount) errors.Add($"Task count mismatch: expected {expected.TaskCount}, actual {tasks}.");
            if (runs != expected.RunCount) errors.Add($"Run count mismatch: expected {expected.RunCount}, actual {runs}.");
            if (events != expected.EventCount) errors.Add($"Event count mismatch: expected {expected.EventCount}, actual {events}.");
            if (artifacts != expected.ArtifactCount) errors.Add($"Artifact count mismatch: expected {expected.ArtifactCount}, actual {artifacts}.");
            if (attachments != expected.AttachmentCount) errors.Add($"Attachment count mismatch: expected {expected.AttachmentCount}, actual {attachments}.");
        }

        return new(errors.Count == 0, integrity, projects, tasks, runs, events, artifacts, attachments, [.. errors]);
    }

    private static string RebasePath(string existingPath, string oldRoot, string newRoot)
    {
        if (string.IsNullOrWhiteSpace(existingPath)) return existingPath;
        var fullOld = Path.GetFullPath(oldRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullExisting = Path.GetFullPath(existingPath);
        if (!fullExisting.StartsWith(fullOld, StringComparison.OrdinalIgnoreCase)) return existingPath;
        var relative = Path.GetRelativePath(fullOld, fullExisting);
        return Path.GetFullPath(Path.Combine(newRoot, relative));
    }

    private static void CopyDirectoryContents(string sourceDir, string destDir, bool skipLockFiles, CancellationToken ct)
    {
        if (!Directory.Exists(sourceDir)) return;
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (skipLockFiles && Path.GetFileName(file).Equals("owner.lock", StringComparison.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(sourceDir, file);
            var target = Path.Combine(destDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
