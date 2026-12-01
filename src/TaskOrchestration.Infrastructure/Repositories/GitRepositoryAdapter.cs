using System.IO.Compression;
using System.Text.RegularExpressions;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Artifacts;

namespace TaskOrchestration.Infrastructure.Repositories;

public sealed class GitRepositoryAdapter(RepositoryCommand command, RepositoryOptions options) : IRepositoryAdapter
{
    public RepositoryType Type => RepositoryType.Git;
    private Task<string> Git(string cwd, CancellationToken ct, params string[] args) =>
        command.CheckedAsync(options.GitExecutable, ["-c", "core.quotePath=false", .. args], cwd, options.CommandTimeoutSeconds, ct);

    public async Task<BranchReference[]> ListBranchesAsync(ProjectDto project, CancellationToken ct = default)
    {
        var output = await Git(Environment.CurrentDirectory, ct, "ls-remote", "--heads", "--", project.RepositoryUrl);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim().Split('\t'))
            .Where(x => x.Length == 2 && x[1].StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(x => new BranchReference(Type, x[1][11..], x[1][11..], project.RepositoryUrl)).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
    }

    public async Task<string> ResolveAsync(BranchReference branch, CancellationToken ct = default)
    {
        var output = await Git(Environment.CurrentDirectory, ct, "ls-remote", "--heads", "--", branch.Location, "refs/heads/" + branch.Key);
        var entry = output.Split('\n').Select(x => x.Trim().Split('\t')).SingleOrDefault(x => x.Length == 2 && x[1] == "refs/heads/" + branch.Key);
        return entry?[0] ?? throw new RepositoryException("branch_not_found", $"Git branch '{branch.Key}' no longer exists.");
    }

    public async Task<RepositoryCheckout> CheckoutAsync(BranchReference branch, string revision, string destination, string taskBranch, CancellationToken ct = default)
    {
        if (!Regex.IsMatch(revision, "\\A[0-9a-fA-F]{40}([0-9a-fA-F]{24})?\\z")) throw new RepositoryException("invalid_revision", "Git requires an immutable commit id.");
        if (Directory.Exists(destination) || File.Exists(destination)) throw new RepositoryException("workspace_exists", "Checkout destination already exists; inspect it before recovery.");
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        await Git(parent, ct, "clone", "--no-hardlinks", "--no-checkout", "--", branch.Location, destination);
        await Git(destination, ct, "checkout", "-b", taskBranch, revision, "--");
        await Git(destination, ct, "submodule", "update", "--init", "--recursive");
        var result = await InspectAsync(branch, destination, ct);
        if (result.Revision != revision.ToLowerInvariant()) throw new RepositoryException("revision_mismatch", "Git checkout does not match the pinned commit.");
        return result;
    }

    public async Task<RepositoryCheckout> InspectAsync(BranchReference branch, string directory, CancellationToken ct = default)
    {
        var revision = (await Git(directory, ct, "rev-parse", "HEAD")).Trim();
        var taskBranch = (await Git(directory, ct, "symbolic-ref", "--short", "HEAD")).Trim();
        var modules = await Git(directory, ct, "submodule", "status", "--recursive");
        var dependencies = new List<RepositoryDependency>();
        foreach (var line in modules.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] != ' ') throw new RepositoryException("submodule_unprepared", "A submodule is missing, conflicted or differs from its pinned revision: " + line);
            var match = Regex.Match(line, "^ ([0-9a-f]+) (.*?)(?: \\(.*\\))?$");
            if (!match.Success) throw new RepositoryException("submodule_invalid", "Unable to parse submodule revision.");
            var path = match.Groups[2].Value;
            var url = (await Git(Path.Combine(directory, path), ct, "remote", "get-url", "origin")).Trim();
            dependencies.Add(new(path, url, match.Groups[1].Value));
        }
        return new(branch, revision, taskBranch, [.. dependencies]);
    }

    public async Task<RepositoryChange[]> StatusAsync(string directory, CancellationToken ct = default)
    {
        var output = await Git(directory, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all");
        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<RepositoryChange>();
        for (var i = 0; i < entries.Length; i++)
        {
            var status = entries[i][..2]; var path = entries[i][3..];
            var previous = status.Contains('R') || status.Contains('C') ? entries[++i] : null;
            changes.Add(new(path, status, previous));
        }
        return [.. changes];
    }

    public async Task<CollectedChanges> CollectChangesAsync(BranchReference branch, string baseRevision, string directory, CancellationToken ct = default)
    {
        var currentRevision = (await Git(directory, ct, "rev-parse", "HEAD")).Trim();
        var diffRaw = await Git(directory, ct, "diff", "--name-status", "-z", "-M", "-C", baseRevision, "--");
        var tokens = diffRaw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var entries = new List<(string Path, string? PreviousPath, ChangeKind Kind)>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < tokens.Length; i++)
        {
            var code = tokens[i];
            if (code.StartsWith('R') || code.StartsWith('C'))
            {
                var oldPath = tokens[++i];
                var newPath = tokens[++i];
                entries.Add((newPath, oldPath, code.StartsWith('R') ? ChangeKind.Renamed : ChangeKind.Copied));
                seenPaths.Add(newPath);
            }
            else
            {
                var path = tokens[++i];
                var kind = code[0] switch
                {
                    'A' => ChangeKind.Added,
                    'D' => ChangeKind.Deleted,
                    _ => ChangeKind.Modified
                };
                entries.Add((path, null, kind));
                seenPaths.Add(path);
            }
        }

        var untrackedRaw = await Git(directory, ct, "ls-files", "--others", "--exclude-standard", "-z");
        foreach (var path in untrackedRaw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seenPaths.Add(path))
                entries.Add((path, null, ChangeKind.Added));
        }

        var baseExports = entries.Where(e => e.Kind != ChangeKind.Added)
            .Select(e => e.PreviousPath ?? e.Path).Distinct(StringComparer.Ordinal).ToArray();
        var baseContentMap = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (baseExports.Length > 0)
        {
            var tempZip = Path.Combine(Path.GetTempPath(), $"git-base-{Guid.NewGuid():N}.zip");
            try
            {
                foreach (var batch in baseExports.Chunk(100))
                {
                    await Git(directory, ct, ["archive", "--format=zip", $"--output={tempZip}", baseRevision, "--", .. batch]);
                    {
                        using var archive = ZipFile.OpenRead(tempZip);
                        foreach (var entry in archive.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            await using var s = entry.Open();
                            using var ms = new MemoryStream();
                            await s.CopyToAsync(ms, ct);
                            baseContentMap[entry.FullName.Replace('\\', '/')] = ms.ToArray();
                        }
                    }
                    File.Delete(tempZip);
                }
            }
            finally { if (File.Exists(tempZip)) File.Delete(tempZip); }
        }

        var files = new List<CollectedFileChange>();
        foreach (var (path, previousPath, kind) in entries.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            var beforeBytes = kind == ChangeKind.Added ? null : baseContentMap.GetValueOrDefault(previousPath ?? path);
            byte[]? afterBytes = null;
            if (kind != ChangeKind.Deleted)
            {
                var fullPath = Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath)) afterBytes = await File.ReadAllBytesAsync(fullPath, ct);
            }
            var isBinary = ArtifactPackage.IsBinaryBytes(beforeBytes) || ArtifactPackage.IsBinaryBytes(afterBytes);
            files.Add(new(Guid.NewGuid(), path, previousPath, kind, isBinary, false, beforeBytes, afterBytes, new(), new()));
        }

        return new(baseRevision, currentRevision, [.. files]);
    }

    public async Task<DeliverResult> DeliverAsync(BranchReference branch, string baseRevision, string directory, string target,
        string commitMessage, string deliveryKey, Func<CancellationToken, Task>? revalidateBeforePush = null, CancellationToken ct = default)
    {
        var inspected = await InspectAsync(branch, directory, ct);
        var targetBranch = string.IsNullOrWhiteSpace(target) ? inspected.TaskBranch! : target.Trim();
        var marker = $"[task-delivery:{deliveryKey}]";
        var fullMessage = $"{commitMessage.Trim()}\n\n{marker}";

        var existingRemote = await FindDeliveredCommitOnRemoteAsync(branch.Location, directory, targetBranch, marker, ct);
        if (existingRemote is not null)
            return new(DeliveryOutcome.Succeeded, targetBranch, existingRemote, targetBranch, fullMessage, null, null);

        var dirty = await StatusAsync(directory, ct);
        if (dirty.Length > 0)
        {
            await Git(directory, ct, "add", "-A");
            var hasName = await TryGitConfigAsync(directory, "user.name", ct);
            var hasEmail = await TryGitConfigAsync(directory, "user.email", ct);
            if (!hasName || !hasEmail)
            {
                await command.CheckedAsync(options.GitExecutable,
                    ["-c", "user.name=TaskOrchestration", "-c", "user.email=task@orchestration.local", "commit", "-m", fullMessage],
                    directory, options.CommandTimeoutSeconds, ct);
            }
            else
            {
                await Git(directory, ct, "commit", "-m", fullMessage);
            }
        }
        else
        {
            var head = (await Git(directory, ct, "rev-parse", "HEAD")).Trim();
            if (head == baseRevision)
                return new(DeliveryOutcome.Failed, targetBranch, null, targetBranch, fullMessage, "no_changes_to_deliver", "工作区相对基准版本没有任何代码变更。");
            var markerCommit = (await Git(directory, ct, "log", "HEAD", "-n", "1", $"--grep={marker}", "--fixed-strings", "--format=%H")).Trim();
            if (string.IsNullOrEmpty(markerCommit))
            {
                // Agent-created commits need the same durable remote identity as commits created here. Keep their history intact.
                await command.CheckedAsync(options.GitExecutable,
                    ["-c", "user.name=TaskOrchestration", "-c", "user.email=task@orchestration.local", "commit", "--allow-empty", "-m", fullMessage],
                    directory, options.CommandTimeoutSeconds, ct);
            }
        }

        var remoteList = await Git(directory, ct, "ls-remote", "--heads", "--", branch.Location, $"refs/heads/{targetBranch}");
        if (!string.IsNullOrWhiteSpace(remoteList))
        {
            await Git(directory, ct, "fetch", "--no-tags", "--", branch.Location, $"+refs/heads/{targetBranch}:refs/remotes/origin/__delivery_target");
            var isAncestor = await command.RunAsync(new(options.GitExecutable, ["merge-base", "--is-ancestor", "refs/remotes/origin/__delivery_target", "HEAD"], directory), options.CommandTimeoutSeconds, ct);
            if (isAncestor.ExitCode != 0)
            {
                var isSharedTarget = !string.IsNullOrWhiteSpace(target) && target.Trim() != inspected.TaskBranch;
                if (!isSharedTarget)
                    return new(DeliveryOutcome.Conflict, targetBranch, null, targetBranch, fullMessage, "delivery_conflict",
                        $"远端分支 '{targetBranch}' 存在并发提交（non-fast-forward），未强制覆盖。");

                var rebaseArgs = (!await TryGitConfigAsync(directory, "user.name", ct) || !await TryGitConfigAsync(directory, "user.email", ct))
                    ? new[] { "-c", "user.name=TaskOrchestration", "-c", "user.email=task@orchestration.local", "rebase", "refs/remotes/origin/__delivery_target" }
                    : new[] { "rebase", "refs/remotes/origin/__delivery_target" };
                var rebase = await command.RunAsync(new(options.GitExecutable, rebaseArgs, directory), options.CommandTimeoutSeconds, ct);
                if (rebase.Completion != ProcessCompletion.Exited || rebase.ExitCode != 0)
                {
                    await command.RunAsync(new(options.GitExecutable, ["rebase", "--abort"], directory), 30, CancellationToken.None);
                    return new(DeliveryOutcome.Conflict, targetBranch, null, targetBranch, fullMessage, "delivery_conflict",
                        $"集成远端分支 '{targetBranch}' 的并发提交时发生冲突，请处理冲突后重试。");
                }
                if (revalidateBeforePush is not null) await revalidateBeforePush(ct);
            }
        }

        var push = await command.RunAsync(new(options.GitExecutable, ["push", "--", branch.Location, $"HEAD:refs/heads/{targetBranch}"],
            directory, new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "Never" }),
            options.CommandTimeoutSeconds, ct);

        if (push.Completion == ProcessCompletion.Exited && push.ExitCode == 0)
        {
            var pushedSha = (await Git(directory, ct, "rev-parse", "HEAD")).Trim();
            return new(DeliveryOutcome.Succeeded, targetBranch, pushedSha, targetBranch, fullMessage, null, null);
        }

        var stderr = push.StandardError ?? "";
        if (stderr.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("fetch first", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("rejected", StringComparison.OrdinalIgnoreCase))
        {
            return new(DeliveryOutcome.Conflict, targetBranch, null, targetBranch, fullMessage, "delivery_conflict",
                $"推送到 '{targetBranch}' 被远端拒绝（non-fast-forward）：{stderr.Trim()}");
        }

        return await InspectDeliveryAsync(branch, directory, targetBranch, deliveryKey, ct);
    }

    public async Task<DeliverResult> InspectDeliveryAsync(BranchReference branch, string directory, string target, string deliveryKey, CancellationToken ct = default)
    {
        var targetBranch = string.IsNullOrWhiteSpace(target) ? (await InspectAsync(branch, directory, ct)).TaskBranch! : target.Trim();
        var marker = $"[task-delivery:{deliveryKey}]";
        try
        {
            var found = await FindDeliveredCommitOnRemoteAsync(branch.Location, directory, targetBranch, marker, ct);
            if (found is not null)
                return new(DeliveryOutcome.Succeeded, targetBranch, found, targetBranch, null, null, null);
            return new(DeliveryOutcome.Uncertain, targetBranch, null, targetBranch, null, "delivery_uncertain",
                $"尚未在远端分支 '{targetBranch}' 确认包含交付标识 {marker} 的提交，请核实远端状态。");
        }
        catch (Exception ex)
        {
            return new(DeliveryOutcome.Uncertain, targetBranch, null, targetBranch, null, "delivery_uncertain",
                $"核实远端分支 '{targetBranch}' 失败：{ex.Message}");
        }
    }

    private async Task<string?> FindDeliveredCommitOnRemoteAsync(string remoteUrl, string directory, string targetBranch, string marker, CancellationToken ct)
    {
        var remoteHeads = await Git(directory, ct, "ls-remote", "--heads", "--", remoteUrl, $"refs/heads/{targetBranch}");
        if (string.IsNullOrWhiteSpace(remoteHeads)) return null;
        await Git(directory, ct, "fetch", "--no-tags", "--", remoteUrl, $"+refs/heads/{targetBranch}:refs/remotes/origin/__inspect");
        var sha = (await Git(directory, ct, "log", "refs/remotes/origin/__inspect", "-n", "1", $"--grep={marker}", "--fixed-strings", "--format=%H")).Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    private async Task<bool> TryGitConfigAsync(string directory, string key, CancellationToken ct)
    {
        var result = await command.RunAsync(new(options.GitExecutable, ["config", "--get", key], directory), 15, ct);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput);
    }
}
