using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Processes;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Infrastructure.Workspaces;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class WorkspaceCleanupService(DatabaseStore store, StoragePaths paths, TimeProvider clock,
    RepositoryOptions? repoOptions = null, ITaskEventNotifier? notifier = null)
{
    private DateTimeOffset Now => clock.GetUtcNow();

    public async Task<CleanupSummaryDto> RunAsync(bool respectAutoSetting = true, TimeSpan? unboundAttachmentMaxAge = null, CancellationToken ct = default)
    {
        var attachmentCutoff = Now - (unboundAttachmentMaxAge ?? TimeSpan.FromHours(24));
        var cleanedAttachments = await CleanupUnboundAttachmentsAsync(attachmentCutoff, ct);

        var (candidates, batchSkipped) = await PrepareCandidatesAsync(respectAutoSetting, ct);
        var events = new List<TaskEventRecord>();
        var touchedTasks = new HashSet<Guid>();
        var cleanedWorkspaces = 0;

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Directory.Exists(candidate.TargetDirectory))
                    DeleteDirectorySafe(candidate.TargetDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await MarkCleanupResultAsync(candidate.WorkspaceId, WorkspaceCleanupStatus.Active, null,
                    $"清理目录失败：{ex.Message}", null, ct);
                continue;
            }

            await MarkCleanupResultAsync(candidate.WorkspaceId, WorkspaceCleanupStatus.Cleaned, Now, null,
                evt => { events.Add(evt); touchedTasks.Add(candidate.TaskId); }, ct);
            cleanedWorkspaces++;
        }

        if (notifier is not null && (batchSkipped.Events.Length > 0 || events.Count > 0))
        {
            await using var db = store.CreateContext();
            var allEvents = batchSkipped.Events.Concat(events.Select(TaskProjection.ToEventDto)).ToArray();
            var taskIds = touchedTasks.Concat(batchSkipped.UpdatedTasks.Select(t => t.Id)).Distinct().ToArray();
            var tasks = taskIds.Length == 0 ? [] : await db.Tasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToListAsync(ct);
            var cards = await TaskProjection.BuildCardsAsync(db, tasks, ct);
            try { await notifier.PublishAsync(new(allEvents, cards), CancellationToken.None); } catch { }
        }

        return new(cleanedWorkspaces, batchSkipped.Events.Length, cleanedAttachments);
    }

    private sealed record CleanupCandidate(Guid WorkspaceId, Guid TaskId, string TargetDirectory);

    private async Task<(List<CleanupCandidate> Candidates, TaskNotificationBatch SkippedBatch)> PrepareCandidatesAsync(
        bool respectAutoSetting, CancellationToken ct)
    {
        return await store.WriteAsync(async db =>
        {
            var settings = await ConfigurationService.RuntimeAsync(db, ct);
            if (respectAutoSetting && !settings.AutoCleanupWorkspaces)
                return ([], new TaskNotificationBatch([], []));

            var now = Now;
            var completedCutoff = now.AddDays(-settings.CompletedWorkspaceRetentionDays);
            var failedCutoff = now.AddDays(-settings.FailedWorkspaceRetentionDays);

            var activeWorkspaces = await db.Workspaces
                .Where(w => w.CleanupStatus == WorkspaceCleanupStatus.Active || w.CleanupStatus == WorkspaceCleanupStatus.PendingCleanup)
                .ToListAsync(ct);
            if (activeWorkspaces.Count == 0) return ([], new TaskNotificationBatch([], []));

            var taskIds = activeWorkspaces.Select(w => w.TaskId).Distinct().ToArray();
            var tasks = await db.Tasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
            var activeWorks = await db.WorkItems.AsNoTracking()
                .Where(w => w.TaskId.HasValue && taskIds.Contains(w.TaskId.Value) &&
                    (w.Status == WorkItemStatus.Pending || w.Status == WorkItemStatus.Leased ||
                     w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.Reconciling))
                .Select(w => w.TaskId!.Value).Distinct().ToHashSetAsync(ct);
            var pendingInputs = await db.TaskInputs.AsNoTracking()
                .Where(i => taskIds.Contains(i.TaskId) &&
                    (i.DeliveryStatus == InputDeliveryStatus.Pending || i.DeliveryStatus == InputDeliveryStatus.Uncertain))
                .Select(i => i.TaskId).Distinct().ToHashSetAsync(ct);
            var savedChangeSets = await db.Artifacts.AsNoTracking()
                .Where(a => taskIds.Contains(a.TaskId) && a.Kind == ArtifactKind.ChangeSet)
                .ToListAsync(ct);

            var result = new List<CleanupCandidate>();
            var skippedEvents = new List<TaskEventRecord>();
            var touched = new HashSet<Guid>();

            foreach (var ws in activeWorkspaces)
            {
                if (!tasks.TryGetValue(ws.TaskId, out var task)) continue;
                if (task.CancellationRequested || task.DeliveryStatus == DeliveryStatus.Uncertain) continue;
                if (ws.OwningRunId is not null || activeWorks.Contains(ws.TaskId) || pendingInputs.Contains(ws.TaskId)) continue;

                var eligible = task.Status switch
                {
                    TaskStatus.Completed => task.UpdatedAtUtc <= completedCutoff,
                    TaskStatus.Failed => task.UpdatedAtUtc <= failedCutoff,
                    _ => false // Never auto-clean Active, Ready, WaitingInput, Delivering, Verifying, or Cancelled.
                };
                if (!eligible) continue;

                var genDir = ResolveGenerationDirectory(ws);
                if (genDir is null) continue;

                if (HasActiveRunnerLockOrManifest(genDir, ws.TaskId, ws.Generation)) continue;

                if (task.Status == TaskStatus.Failed && ws.CleanupStatus != WorkspaceCleanupStatus.PendingCleanup)
                {
                    var hasIntactChangeSet = savedChangeSets.Any(a => a.TaskId == ws.TaskId && File.Exists(a.Path));
                    if (!hasIntactChangeSet && await HasUnpreservedChangesAsync(ws, genDir, ct))
                    {
                        const string reason = "失败任务工作区尚未生成完整成果档案且存在未保存改动，已保留目录。";
                        ws.CleanupStatus = WorkspaceCleanupStatus.Skipped;
                        ws.CleanupMessage = reason;
                        var evt = new TaskEventRecord
                        {
                            SourceEventId = Guid.NewGuid(),
                            TaskId = ws.TaskId,
                            Type = "workspace.cleanup_skipped",
                            PayloadJson = JsonData.Write(new { workspaceId = ws.Id, generation = ws.Generation, reason }),
                            CreatedAtUtc = now
                        };
                        db.Events.Add(evt);
                        skippedEvents.Add(evt);
                        touched.Add(ws.TaskId);
                        continue;
                    }
                }

                ws.CleanupStatus = WorkspaceCleanupStatus.PendingCleanup;
                ws.CleanupMessage = null;
                result.Add(new(ws.Id, ws.TaskId, genDir));
            }

            await db.SaveChangesAsync(ct);
            var touchedTasks = touched.Count == 0 ? [] : await db.Tasks.AsNoTracking().Where(t => touched.Contains(t.Id)).ToListAsync(ct);
            return (result, new TaskNotificationBatch(skippedEvents.Select(TaskProjection.ToEventDto).ToArray(),
                await TaskProjection.BuildCardsAsync(db, touchedTasks, ct)));
        }, ct);
    }

    private string? ResolveGenerationDirectory(WorkspaceRecord ws)
    {
        var baseWorkspaces = Path.GetFullPath(paths.Workspaces).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(paths.Workspaces, ws.TaskId.ToString("N"), $"g{ws.Generation}"));
        if (!candidate.StartsWith(baseWorkspaces, StringComparison.OrdinalIgnoreCase)) return null;
        if (Directory.Exists(candidate)) return candidate;

        var direct = Path.GetFullPath(ws.Path);
        if (direct.StartsWith(baseWorkspaces, StringComparison.OrdinalIgnoreCase) && Directory.Exists(direct))
            return direct;
        return candidate; // Non-existent still transitions to Cleaned cleanly.
    }

    private bool HasActiveRunnerLockOrManifest(string genDir, Guid taskId, int generation)
    {
        var lockFile = Path.Combine(genDir, "owner.lock");
        if (File.Exists(lockFile))
        {
            try { using var s = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return true; }
        }

        var metadata = Path.Combine(genDir, "workspace.json");
        if (File.Exists(metadata))
        {
            try
            {
                var local = JsonSerializer.Deserialize<WorkspaceManifest>(File.ReadAllText(metadata), JsonData.Options);
                if (local?.OwningRunId is not null) return true;
            }
            catch { return true; }
        }

        var manifestsDir = Path.Combine(paths.Root, "runner", "manifests");
        if (Directory.Exists(manifestsDir))
        {
            foreach (var file in Directory.EnumerateFiles(manifestsDir, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("work", out var claim)) continue;
                    if (!claim.TryGetProperty("work", out var work)) continue;
                    var tid = work.TryGetProperty("taskId", out var tProp) && tProp.ValueKind == JsonValueKind.String ? Guid.Parse(tProp.GetString()!) : Guid.Empty;
                    if (tid != taskId) continue;
                    var gen = root.TryGetProperty("workspaceGeneration", out var gProp) ? gProp.GetInt32() : work.GetProperty("generation").GetInt32();
                    if (gen != generation) continue;
                    if (root.TryGetProperty("process", out var proc) && proc.ValueKind == JsonValueKind.Object)
                    {
                        var pid = proc.GetProperty("processId").GetInt32();
                        var started = proc.GetProperty("startedAtUtc").GetDateTimeOffset();
                        if (WindowsProcessHost.IsProcessAlive(new(pid, started))) return true;
                    }
                    var exitConfirmed = root.TryGetProperty("processExitConfirmed", out var ec) && ec.GetBoolean();
                    if (!exitConfirmed) return true;
                }
                catch { return true; }
            }
        }
        return false;
    }

    private async Task<bool> HasUnpreservedChangesAsync(WorkspaceRecord ws, string genDir, CancellationToken ct)
    {
        var codeDir = Directory.Exists(Path.Combine(genDir, "code")) ? Path.Combine(genDir, "code") : ws.Path;
        if (!Directory.Exists(codeDir)) return false;

        try
        {
            var host = new WindowsProcessHost();
            var cmd = new RepositoryCommand(host);
            var options = repoOptions ?? new RepositoryOptions();
            if (ws.RepositoryType == RepositoryType.Git)
            {
                var status = await cmd.RunAsync(new(options.GitExecutable, ["status", "--porcelain"], codeDir), 20, ct);
                if (status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput)) return true;
                if (!string.IsNullOrWhiteSpace(ws.BaseRevision))
                {
                    var head = await cmd.RunAsync(new(options.GitExecutable, ["rev-parse", "HEAD"], codeDir), 20, ct);
                    if (head.ExitCode == 0 && !string.Equals(head.StandardOutput.Trim(), ws.BaseRevision.Trim(), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            else
            {
                var status = await cmd.RunAsync(new(options.SvnExecutable, ["--non-interactive", "status"], codeDir), 20, ct);
                return status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.StandardOutput);
            }
        }
        catch
        {
            // Conservative: when repository CLI cannot be verified, preserve Failed workspace directory.
            return true;
        }
    }

    private Task MarkCleanupResultAsync(Guid workspaceId, WorkspaceCleanupStatus status, DateTimeOffset? cleanedAt,
        string? message, Action<TaskEventRecord>? collectEvent, CancellationToken ct) =>
        store.WriteAsync(async db =>
        {
            var ws = await db.Workspaces.FindAsync([workspaceId], ct);
            if (ws is null) return true;
            ws.CleanupStatus = status;
            ws.CleanedAtUtc = cleanedAt;
            ws.CleanupMessage = message;
            if (status == WorkspaceCleanupStatus.Cleaned)
            {
                var evt = new TaskEventRecord
                {
                    SourceEventId = Guid.NewGuid(),
                    TaskId = ws.TaskId,
                    Type = "workspace.cleaned",
                    PayloadJson = JsonData.Write(new { workspaceId = ws.Id, generation = ws.Generation }),
                    CreatedAtUtc = Now
                };
                db.Events.Add(evt);
                collectEvent?.Invoke(evt);
            }
            return true;
        }, ct);

    private async Task<int> CleanupUnboundAttachmentsAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var expired = await store.WriteAsync(async db =>
        {
            var rows = await db.Attachments.Where(x => x.TaskId == null && x.CreatedAtUtc <= cutoff).ToListAsync(ct);
            if (rows.Count == 0) return Array.Empty<string>();
            var pathsToDelete = rows.Select(x => x.Path).ToArray();
            db.Attachments.RemoveRange(rows);
            return pathsToDelete;
        }, ct);

        var attachRoot = Path.GetFullPath(paths.Attachments).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var file in expired)
        {
            try
            {
                var full = Path.GetFullPath(file);
                if (full.StartsWith(attachRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    File.Delete(full);
            }
            catch { }
        }
        return expired.Length;
    }

    private static void DeleteDirectorySafe(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(directory, recursive: true);
    }
}
