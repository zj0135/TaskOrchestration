using System.Xml.Linq;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Repositories;

public sealed class SvnRepositoryAdapter(RepositoryCommand command, RepositoryOptions options) : IRepositoryAdapter
{
    public RepositoryType Type => RepositoryType.Svn;
    private async Task<XDocument> Xml(string cwd, CancellationToken ct, params string[] args) => XDocument.Parse(await Svn(cwd, ct, ["--xml", .. args]));
    private Task<string> Svn(string cwd, CancellationToken ct, params string[] args) => command.CheckedAsync(options.SvnExecutable, ["--non-interactive", .. args], cwd, options.CommandTimeoutSeconds, ct);
    private static string Url(string root, string path) => root.TrimEnd('/') + "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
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
}
