using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Core.Abstractions;

public sealed record RepositoryDependency(string Path, string Location, string Revision);
public sealed record RepositoryCheckout(BranchReference Branch, string Revision, string? TaskBranch, RepositoryDependency[] Dependencies);
public sealed record RepositoryChange(string Path, string Status, string? PreviousPath = null);

public interface IRepositoryAdapter
{
    RepositoryType Type { get; }
    Task<BranchReference[]> ListBranchesAsync(ProjectDto project, CancellationToken ct = default);
    Task<string> ResolveAsync(BranchReference branch, CancellationToken ct = default);
    Task<RepositoryCheckout> CheckoutAsync(BranchReference branch, string revision, string destination, string taskBranch, CancellationToken ct = default);
    Task<RepositoryChange[]> StatusAsync(string directory, CancellationToken ct = default);
    Task<RepositoryCheckout> InspectAsync(BranchReference branch, string directory, CancellationToken ct = default);
}
