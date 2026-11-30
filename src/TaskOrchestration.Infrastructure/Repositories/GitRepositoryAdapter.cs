using System.Text.RegularExpressions;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Repositories;

public sealed class GitRepositoryAdapter(RepositoryCommand command, RepositoryOptions options) : IRepositoryAdapter
{
    public RepositoryType Type => RepositoryType.Git;
    private Task<string> Git(string cwd, CancellationToken ct, params string[] args) => command.CheckedAsync(options.GitExecutable, args, cwd, options.CommandTimeoutSeconds, ct);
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
}
