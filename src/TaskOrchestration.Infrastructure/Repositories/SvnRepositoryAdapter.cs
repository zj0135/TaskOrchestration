using System.Text.RegularExpressions;
using System.Xml.Linq;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Artifacts;

namespace TaskOrchestration.Infrastructure.Repositories;

public sealed class SvnRepositoryAdapter(RepositoryCommand command, RepositoryOptions options) : IRepositoryAdapter
{
    public RepositoryType Type => RepositoryType.Svn;
    private async Task<XDocument> Xml(string cwd, CancellationToken ct, params string[] args) => XDocument.Parse(await Svn(cwd, ct, ["--xml", .. args]));
    private Task<string> Svn(string cwd, CancellationToken ct, params string[] args) => command.CheckedAsync(options.SvnExecutable, ["--non-interactive", .. args], cwd, options.CommandTimeoutSeconds, ct);
    private static string Url(string root, string path) => root.TrimEnd('/') + "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
    private static string Peg(string path, string revision = "") => path + "@" + revision;

    public async Task<BranchReference[]> ListBranchesAsync(ProjectDto project, CancellationToken ct = default)
    {
        var layout = project.SvnBranchLayout ?? throw new RepositoryException("svn_layout_missing", "SVN branch layout is required.");
        var branches = new Dictionary<string, BranchReference>(StringComparer.Ordinal);
        async Task Add(string path, string name)
        {
            var url = Url(project.RepositoryUrl, path);
            var info = await Xml(Environment.CurrentDirectory, ct, "info", "--", Peg(url));
            if ((string?)info.Root?.Element("entry")?.Attribute("kind") != "dir") throw new RepositoryException("svn_branch_not_directory", "SVN branch must be a directory: " + path);
            branches[path] = new(Type, path, name, url);
        }
        if (layout.TrunkPath is { } trunk) await Add(trunk, trunk);
        if (layout.BranchesPath is { } parent)
        {
            var entries = await Xml(Environment.CurrentDirectory, ct, "list", "--", Peg(Url(project.RepositoryUrl, parent)));
            foreach (var entry in entries.Descendants("entry").Where(x => (string?)x.Attribute("kind") == "dir"))
            {
                var name = entry.Element("name")!.Value;
                var path = parent.TrimEnd('/') + "/" + name;
                branches[path] = new(Type, path, name, Url(project.RepositoryUrl, path));
            }
        }
        foreach (var mapping in layout.ExplicitBranches) await Add(mapping.Path, mapping.Name);
        return branches.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
    }

    public async Task<string> ResolveAsync(BranchReference branch, CancellationToken ct = default)
    {
        var info = await Xml(Environment.CurrentDirectory, ct, "info", "--", Peg(branch.Location));
        return info.Root?.Element("entry")?.Attribute("revision")?.Value ?? throw new RepositoryException("svn_revision_missing", "SVN did not return a revision.");
    }

    public async Task<RepositoryCheckout> CheckoutAsync(BranchReference branch, string revision, string destination, string taskBranch, CancellationToken ct = default)
    {
        if (!long.TryParse(revision, out var value) || value < 0) throw new RepositoryException("invalid_revision", "SVN requires a numeric pinned revision.");
        if (Directory.Exists(destination) || File.Exists(destination)) throw new RepositoryException("workspace_exists", "Checkout destination already exists; inspect it before recovery.");
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        // Do not ignore externals: checkout failures (including nested externals) must fail initialization.
        await Svn(parent, ct, "checkout", "-r", revision, "--", Peg(branch.Location, revision), destination);
        var result = await InspectAsync(branch, destination, ct);
        if (result.Revision != revision) throw new RepositoryException("revision_mismatch", "SVN working copy does not match the pinned revision.");
        return result;
    }

    public async Task<RepositoryCheckout> InspectAsync(BranchReference branch, string directory, CancellationToken ct = default)
    {
        var info = await Xml(directory, ct, "info", "--depth", "infinity", "--include-externals", "--", ".");
        var entries = info.Descendants("entry").ToArray();
        var root = entries.FirstOrDefault(x => (string?)x.Attribute("path") == ".") ?? throw new RepositoryException("svn_working_copy_invalid", "Missing SVN working copy root.");
        if (root.Element("url")?.Value.TrimEnd('/') != branch.Location.TrimEnd('/')) throw new RepositoryException("svn_url_mismatch", "SVN working copy URL differs from the selected branch.");
        var status = await Xml(directory, ct, "status", "--", ".");
        var dependencies = new List<RepositoryDependency>();
        foreach (var entry in status.Descendants("entry"))
        {
            var wc = entry.Element("wc-status");
            if ((string?)wc?.Attribute("item") == "incomplete") throw new RepositoryException("svn_checkout_incomplete", "SVN checkout is incomplete.");
            if ((string?)wc?.Attribute("item") != "external" && (string?)wc?.Attribute("file-external") != "true") continue;
            var path = entry.Attribute("path")!.Value;
            if (!Directory.Exists(Path.Combine(directory, path)) && !File.Exists(Path.Combine(directory, path)))
                throw new RepositoryException("svn_external_missing", "SVN external is missing from the working copy: " + path);
            var external = await Xml(directory, ct, "info", "--", Peg(path));
            var externalEntry = external.Root!.Element("entry")!;
            dependencies.Add(new(path, externalEntry.Element("url")!.Value, externalEntry.Attribute("revision")!.Value));
        }
        return new(branch, root.Attribute("revision")!.Value, null, dependencies.Distinct().ToArray());
    }

    public async Task<RepositoryChange[]> StatusAsync(string directory, CancellationToken ct = default)
    {
        var status = await Xml(directory, ct, "status", "--", ".");
        return status.Descendants("entry").Where(x => (string?)x.Element("wc-status")?.Attribute("item") != "external" &&
                ((string?)x.Element("wc-status")?.Attribute("item") is not ("normal" or "none") || (string?)x.Element("wc-status")?.Attribute("props") is not ("normal" or "none")))
            .Select(x => new RepositoryChange(x.Attribute("path")!.Value, $"{x.Element("wc-status")?.Attribute("item")?.Value}/{x.Element("wc-status")?.Attribute("props")?.Value}")).ToArray();
    }

    public async Task<CollectedChanges> CollectChangesAsync(BranchReference branch, string baseRevision, string directory, CancellationToken ct = default)
    {
        var infoDoc = await Xml(directory, ct, "info", "--", ".");
        var rootEntry = infoDoc.Root?.Element("entry") ?? throw new RepositoryException("svn_working_copy_invalid", "Missing SVN working copy root.");
        var currentRevision = rootEntry.Attribute("revision")?.Value ?? baseRevision;
        var status = await Xml(directory, ct, "status", "--", ".");

        // SVN reports an unversioned directory once, without its children. Stage it using SVN's own ignore rules,
        // then collect the resulting file entries so the package and eventual commit contain the same additions.
        var unversionedPaths = status.Descendants("entry")
            .Where(e => (string?)e.Element("wc-status")?.Attribute("item") == "unversioned")
            .Select(e => e.Attribute("path")!.Value).ToArray();
        foreach (var batch in unversionedPaths.Chunk(100))
            await Svn(directory, ct, ["add", "--parents", "--", .. batch.Select(path => Peg(path))]);
        if (unversionedPaths.Length > 0) status = await Xml(directory, ct, "status", "--", ".");

        var files = new List<CollectedFileChange>();
        foreach (var entry in status.Descendants("entry"))
        {
            var wc = entry.Element("wc-status");
            if (wc is null) continue;
            var itemStatus = (string?)wc.Attribute("item") ?? "none";
            var propsStatus = (string?)wc.Attribute("props") ?? "none";
            if (itemStatus == "external" || (string?)wc.Attribute("file-external") == "true") continue;
            if (itemStatus is "normal" or "none" && propsStatus is "normal" or "none") continue;

            var relPath = entry.Attribute("path")!.Value.Replace('\\', '/');
            var localFull = Path.Combine(directory, relPath.Replace('/', Path.DirectorySeparatorChar));
            var isCopied = (string?)wc.Attribute("copied") == "true";
            var hasPropChange = propsStatus is not ("normal" or "none");

            var kind = itemStatus switch
            {
                "added" or "unversioned" => isCopied ? ChangeKind.Copied : ChangeKind.Added,
                "deleted" or "missing" => ChangeKind.Deleted,
                "normal" when hasPropChange => ChangeKind.PropertyChanged,
                _ => ChangeKind.Modified
            };

            string? previousPath = null;
            string? sourceUrl = null;
            var sourceRev = baseRevision;

            if (isCopied)
            {
                var itemInfo = await Xml(directory, ct, "info", "--", localFull);
                var itemEntry = itemInfo.Root?.Element("entry");
                var repoRoot = itemEntry?.Element("repository")?.Element("root")?.Value?.TrimEnd('/');
                var wcInfo = itemEntry?.Element("wc-info");
                var copiedFromUrl = wcInfo?.Element("copy-from-url")?.Value ?? wcInfo?.Element("copied-from-url")?.Value;
                var copiedFromRev = wcInfo?.Element("copy-from-rev")?.Value ?? wcInfo?.Element("copied-from-rev")?.Value;
                if (!string.IsNullOrWhiteSpace(copiedFromUrl))
                {
                    sourceUrl = copiedFromUrl;
                    sourceRev = copiedFromRev ?? baseRevision;
                    var branchBase = branch.Location.TrimEnd('/');
                    previousPath = copiedFromUrl.StartsWith(branchBase + "/", StringComparison.OrdinalIgnoreCase)
                        ? Uri.UnescapeDataString(copiedFromUrl[(branchBase.Length + 1)..])
                        : repoRoot is not null && copiedFromUrl.StartsWith(repoRoot, StringComparison.Ordinal)
                            ? Uri.UnescapeDataString(copiedFromUrl[repoRoot.Length..].TrimStart('/'))
                            : copiedFromUrl;
                }
            }
            else if (kind is not ChangeKind.Added)
            {
                sourceUrl = Url(branch.Location, relPath);
            }

            var isDirectory = Directory.Exists(localFull);
            var beforeProps = new Dictionary<string, string>(StringComparer.Ordinal);
            var afterProps = new Dictionary<string, string>(StringComparer.Ordinal);
            if (hasPropChange)
            {
                if (sourceUrl is not null)
                    beforeProps = await ReadPropertiesAsync(directory, Peg(sourceUrl, sourceRev), sourceRev, ct);
                if (kind != ChangeKind.Deleted && (File.Exists(localFull) || Directory.Exists(localFull)))
                    afterProps = await ReadPropertiesAsync(directory, localFull, null, ct);
            }

            byte[]? beforeBytes = null;
            if (!isDirectory && sourceUrl is not null && kind != ChangeKind.Added)
            {
                var tempFile = Path.Combine(Path.GetTempPath(), $"svn-base-{Guid.NewGuid():N}.bin");
                try
                {
                    var exp = await command.RunAsync(new(options.SvnExecutable,
                        ["--non-interactive", "export", "--force", "-r", sourceRev, "--", Peg(sourceUrl, sourceRev), tempFile], directory),
                        options.CommandTimeoutSeconds, ct);
                    if (exp.ExitCode == 0 && File.Exists(tempFile))
                        beforeBytes = await File.ReadAllBytesAsync(tempFile, ct);
                }
                finally { if (File.Exists(tempFile)) File.Delete(tempFile); }
            }

            byte[]? afterBytes = null;
            if (!isDirectory && kind != ChangeKind.Deleted && File.Exists(localFull))
                afterBytes = await File.ReadAllBytesAsync(localFull, ct);

            // Skip pure added/normal directories without property changes; keep directories if they have property changes.
            if (isDirectory && !hasPropChange && beforeBytes is null) continue;

            var isBinary = ArtifactPackage.IsBinaryBytes(beforeBytes) || ArtifactPackage.IsBinaryBytes(afterBytes);
            files.Add(new(Guid.NewGuid(), relPath, previousPath, kind, isBinary, hasPropChange, beforeBytes, afterBytes, beforeProps, afterProps));
        }

        return new(baseRevision, currentRevision, [.. files.OrderBy(f => f.Path, StringComparer.Ordinal)]);
    }

    public async Task<DeliverResult> DeliverAsync(BranchReference branch, string baseRevision, string directory, string target,
        string commitMessage, string deliveryKey, Func<CancellationToken, Task>? revalidateBeforePush = null, CancellationToken ct = default)
    {
        var infoDoc = await Xml(directory, ct, "info", "--", ".");
        var rootEntry = infoDoc.Root?.Element("entry") ?? throw new RepositoryException("svn_working_copy_invalid", "Missing SVN working copy root.");
        var repoRoot = rootEntry.Element("repository")?.Element("root")?.Value?.TrimEnd('/') ?? branch.Location.TrimEnd('/');
        var wcUrl = rootEntry.Element("url")?.Value?.TrimEnd('/') ?? branch.Location.TrimEnd('/');
        var targetPath = string.IsNullOrWhiteSpace(target) ? branch.Key : target.Trim().TrimStart('/');
        var targetUrl = targetPath == branch.Key ? branch.Location.TrimEnd('/') : Url(repoRoot, targetPath);

        var marker = $"[task-delivery:{deliveryKey}]";
        var fullMessage = $"{commitMessage.Trim()}\n\n{marker}";

        var existingRev = await FindDeliveredRevisionAsync(directory, targetUrl, marker, ct);
        if (existingRev is not null)
            return new(DeliveryOutcome.Succeeded, targetPath, existingRev, targetPath, fullMessage, null, null);

        if (!string.Equals(wcUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
        {
            await Svn(directory, ct, "switch", "--ignore-ancestry", "--accept", "postpone", "--", targetUrl, ".");
        }

        var beforeUpdateRev = (await Xml(directory, ct, "info", "--", ".")).Root?.Element("entry")?.Attribute("revision")?.Value;
        await Svn(directory, ct, "update", "--accept", "postpone", "--", ".");
        var postStatus = await Xml(directory, ct, "status", "--", ".");
        var hasConflicts = postStatus.Descendants("entry").Any(e =>
        {
            var wc = e.Element("wc-status");
            return (string?)wc?.Attribute("item") == "conflicted" ||
                   (string?)wc?.Attribute("props") == "conflicted" ||
                   (string?)wc?.Attribute("tree-conflicted") == "true";
        });
        if (hasConflicts)
            return new(DeliveryOutcome.Conflict, targetPath, null, targetPath, fullMessage, "delivery_conflict",
                "SVN 更新工作副本后发现文件或属性冲突，请处理冲突后重试。");

        var afterUpdateRev = (await Xml(directory, ct, "info", "--", ".")).Root?.Element("entry")?.Attribute("revision")?.Value;
        if (afterUpdateRev != beforeUpdateRev && revalidateBeforePush is not null)
            await revalidateBeforePush(ct);

        var changes = await StatusAsync(directory, ct);
        if (changes.Length == 0)
            return new(DeliveryOutcome.Failed, targetPath, null, targetPath, fullMessage, "no_changes_to_deliver", "SVN 工作副本没有需要提交的变更。");

        // Add any unversioned files automatically so newly created files are committed.
        var unversioned = postStatus.Descendants("entry")
            .Where(e => (string?)e.Element("wc-status")?.Attribute("item") == "unversioned")
            .Select(e => e.Attribute("path")!.Value).ToArray();
        if (unversioned.Length > 0)
            await Svn(directory, ct, ["add", "--parents", "--", .. unversioned]);

        var commit = await command.RunAsync(new(options.SvnExecutable,
            ["--non-interactive", "commit", "-m", fullMessage, "--", "."], directory),
            options.CommandTimeoutSeconds, ct);

        if (commit.Completion == ProcessCompletion.Exited && commit.ExitCode == 0)
        {
            var match = Regex.Match(commit.StandardOutput, @"Committed revision (\d+)\.");
            var rev = match.Success ? match.Groups[1].Value : await FindDeliveredRevisionAsync(directory, targetUrl, marker, ct);
            return new(DeliveryOutcome.Succeeded, targetPath, rev, targetPath, fullMessage, null, null);
        }

        var stderr = commit.StandardError ?? "";
        if (stderr.Contains("out of date", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("E155011", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("E160028", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("conflict", StringComparison.OrdinalIgnoreCase))
        {
            return new(DeliveryOutcome.Conflict, targetPath, null, targetPath, fullMessage, "delivery_conflict",
                $"SVN 提交冲突或工作副本过期：{stderr.Trim()}");
        }

        return await InspectDeliveryAsync(branch, directory, targetPath, deliveryKey, ct);
    }

    public async Task<DeliverResult> InspectDeliveryAsync(BranchReference branch, string directory, string target, string deliveryKey, CancellationToken ct = default)
    {
        var targetPath = string.IsNullOrWhiteSpace(target) ? branch.Key : target.Trim().TrimStart('/');
        var marker = $"[task-delivery:{deliveryKey}]";
        try
        {
            var infoDoc = await Xml(directory, ct, "info", "--", ".");
            var repoRoot = infoDoc.Root?.Element("entry")?.Element("repository")?.Element("root")?.Value?.TrimEnd('/') ?? branch.Location.TrimEnd('/');
            var targetUrl = targetPath == branch.Key ? branch.Location.TrimEnd('/') : Url(repoRoot, targetPath);
            var rev = await FindDeliveredRevisionAsync(directory, targetUrl, marker, ct);
            if (rev is not null)
                return new(DeliveryOutcome.Succeeded, targetPath, rev, targetPath, null, null, null);
            return new(DeliveryOutcome.Uncertain, targetPath, null, targetPath, null, "delivery_uncertain",
                $"尚未在 SVN 路径 '{targetPath}' 的日志中确认交付标识 {marker}，请核实仓库状态。");
        }
        catch (Exception ex)
        {
            return new(DeliveryOutcome.Uncertain, targetPath, null, targetPath, null, "delivery_uncertain",
                $"核实 SVN 路径 '{targetPath}' 失败：{ex.Message}");
        }
    }

    private async Task<string?> FindDeliveredRevisionAsync(string cwd, string targetUrl, string marker, CancellationToken ct)
    {
        var log = await Xml(cwd, ct, "log", "-l", "15", "--", Peg(targetUrl));
        var entry = log.Descendants("logentry").FirstOrDefault(e => (e.Element("msg")?.Value ?? "").Contains(marker, StringComparison.Ordinal));
        return entry?.Attribute("revision")?.Value;
    }

    private async Task<Dictionary<string, string>> ReadPropertiesAsync(string cwd, string target, string? revision, CancellationToken ct)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        var args = revision is null
            ? new[] { "--non-interactive", "--xml", "proplist", "--verbose", "--", target }
            : new[] { "--non-interactive", "--xml", "proplist", "--verbose", "-r", revision, "--", target };
        var res = await command.RunAsync(new(options.SvnExecutable, args, cwd), options.CommandTimeoutSeconds, ct);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput)) return props;
        var doc = XDocument.Parse(res.StandardOutput);
        foreach (var p in doc.Descendants("property"))
        {
            var name = p.Attribute("name")?.Value;
            if (!string.IsNullOrWhiteSpace(name)) props[name] = p.Value;
        }
        return props;
    }
}
