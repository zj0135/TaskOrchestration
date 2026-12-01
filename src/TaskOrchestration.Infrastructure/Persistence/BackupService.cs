using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Workspaces;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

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
        bool overwrite = false, CancellationToken ct = default, bool sourceIsolated = false)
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

        var backupOptions = new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = backupDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()).Options;
        await using (var backupDb = new OrchestrationDbContext(backupOptions))
        {
            if (!sourceIsolated && await backupDb.WorkItems.AnyAsync(w => w.Status == WorkItemStatus.Pending || w.Status == WorkItemStatus.Leased ||
                w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.Reconciling, ct))
                throw new InvalidOperationException("备份包含未完成工作。请先停止或隔离原 API/Runner，再使用 --source-isolated 恢复；恢复不会自动重放旧交付。");
        }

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
        var targetDbOptions = new DbContextOptionsBuilder<OrchestrationDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = targetPaths.Database, ForeignKeys = true, Pooling = false }.ToString())
            .Options;
        await using (var db = new OrchestrationDbContext(targetDbOptions))
        {
            foreach (var att in await db.Attachments.ToListAsync(ct))
                att.Path = RebasePath(att.Path, Path.Combine(manifest.SourceRoot, "attachments"), targetPaths.Attachments);
            foreach (var art in await db.Artifacts.ToListAsync(ct))
                art.Path = RebasePath(art.Path, Path.Combine(manifest.SourceRoot, "artifacts"), targetPaths.Artifacts);
            foreach (var ws in await db.Workspaces.ToListAsync(ct))
                ws.Path = RebasePath(ws.Path, Path.Combine(manifest.SourceRoot, "runner", "workspaces"), targetPaths.Workspaces);
            await db.SaveChangesAsync(ct);
        }

        var verified = await VerifyDataDirectoryAsync(targetRootFull, manifest, ct);
        if (!verified.Passed) return verified;
        var recoveryEvents = await ResetRestoredExecutionAsync(targetDbOptions, targetPaths, ct);
        return await VerifyDataDirectoryAsync(targetRootFull, manifest with { EventCount = manifest.EventCount + recoveryEvents }, ct);
    }

    private static async Task<int> ResetRestoredExecutionAsync(DbContextOptions<OrchestrationDbContext> options, StoragePaths paths, CancellationToken ct)
    {
        await using var db = new OrchestrationDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var outstanding = await db.WorkItems.Where(w => w.Status == WorkItemStatus.Pending || w.Status == WorkItemStatus.Leased ||
            w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.Reconciling).ToListAsync(ct);
        var taskIds = outstanding.Where(w => w.TaskId.HasValue).Select(w => w.TaskId!.Value).Distinct().ToArray();
        var uncertainDeliveries = outstanding.Where(w => w.Kind == WorkItemKind.Deliver && w.Status != WorkItemStatus.Pending).Select(w => w.TaskId).ToHashSet();
        var now = DateTimeOffset.UtcNow;
        foreach (var work in outstanding)
        {
            work.Status = WorkItemStatus.Failed;
            work.ProcessExitConfirmed = true;
            work.LeaseOwner = null; work.LeaseToken = null; work.LeaseExpiresAtUtc = null;
            work.LastErrorJson = JsonData.Write(new ApiError("about:blank", "restored_interrupted", 409, "restored_interrupted",
                "原执行环境已隔离；备份中的未完成操作已停止，需显式恢复或核实远端。", work.Id.ToString("N")));
        }
        foreach (var run in await db.Runs.Where(r => taskIds.Contains(r.TaskId) &&
            (r.Status == RunStatus.Preparing || r.Status == RunStatus.Running || r.Status == RunStatus.Cancelling || r.Status == RunStatus.Interrupted)).ToListAsync(ct))
        { run.Status = RunStatus.Interrupted; run.FinishedAtUtc = now; }
        foreach (var input in await db.TaskInputs.Where(i => taskIds.Contains(i.TaskId) && i.DeliveryStatus == InputDeliveryStatus.Sent).ToListAsync(ct))
            input.DeliveryStatus = InputDeliveryStatus.Uncertain;
        foreach (var task in await db.Tasks.Where(t => taskIds.Contains(t.Id)).ToListAsync(ct))
        {
            var uncertain = uncertainDeliveries.Contains(task.Id) || task.DeliveryStatus == DeliveryStatus.Uncertain;
            task.Status = uncertain ? TaskStatus.Delivering : TaskStatus.Failed;
            task.DeliveryStatus = uncertain ? DeliveryStatus.Uncertain : DeliveryStatus.None;
            task.CancellationRequested = false;
            task.UpdatedAtUtc = now;
            task.WaitingReason = uncertain ? "备份恢复前的交付结果需要核实，已阻止重复提交。" : "已从备份恢复并停止原执行尝试，可重试；中断工作区快照已保留，重建使用完整成果与固定基准。";
            db.Events.Add(new() { SourceEventId = Guid.NewGuid(), TaskId = task.Id, Type = "task.restored_interrupted",
                PayloadJson = JsonData.Write(new { uncertainDelivery = uncertain }), CreatedAtUtc = now });
        }
        foreach (var workspace in await db.Workspaces.Where(w => taskIds.Contains(w.TaskId) && w.CleanupStatus != WorkspaceCleanupStatus.Cleaned).ToListAsync(ct))
        {
            workspace.OwningRunId = null;
            workspace.State = "RecoveryRequired";
            var metadata = Path.Combine(paths.Workspaces, workspace.TaskId.ToString("N"), $"g{workspace.Generation}", "workspace.json");
            if (File.Exists(metadata))
            {
                var local = JsonData.Read<WorkspaceManifest>(await File.ReadAllTextAsync(metadata, ct));
                await WorkspaceManager.WriteAtomicAsync(metadata, local with { OwningRunId = null, State = "RecoveryRequired" }, ct);
            }
        }
        db.Runners.RemoveRange(await db.Runners.ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return taskIds.Length;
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
                else
                {
                    await using var file = File.OpenRead(att.Path);
                    if (file.Length != att.LengthBytes) errors.Add($"Attachment length mismatch for '{att.Id}'.");
                    var sha = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                    if (!sha.Equals(att.Sha256, StringComparison.OrdinalIgnoreCase)) errors.Add($"Attachment SHA-256 mismatch for '{att.Id}'.");
                }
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
