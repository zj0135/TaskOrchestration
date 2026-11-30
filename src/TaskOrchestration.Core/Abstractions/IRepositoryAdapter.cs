using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Core.Abstractions;

public sealed record RepositoryDependency(string Path, string Location, string Revision);
public sealed record RepositoryCheckout(BranchReference Branch, string Revision, string? TaskBranch, RepositoryDependency[] Dependencies);
public sealed record RepositoryChange(string Path, string Status, string? PreviousPath = null);
public sealed record CollectedFileChange(Guid FileId, string Path, string? PreviousPath, ChangeKind Kind, bool IsBinary,
    bool HasPropertyChanges, byte[]? BeforeBytes, byte[]? AfterBytes,
    Dictionary<string, string> BeforeProperties, Dictionary<string, string> AfterProperties);
public sealed record CollectedChanges(string BaseRevision, string? CurrentRevision, CollectedFileChange[] Files);

public interface IRepositoryAdapter
{
    RepositoryType Type { get; }
    Task<BranchReference[]> ListBranchesAsync(ProjectDto project, CancellationToken ct = default);
    Task<string> ResolveAsync(BranchReference branch, CancellationToken ct = default);
    Task<RepositoryCheckout> CheckoutAsync(BranchReference branch, string revision, string destination, string taskBranch, CancellationToken ct = default);
    Task<RepositoryChange[]> StatusAsync(string directory, CancellationToken ct = default);
    Task<RepositoryCheckout> InspectAsync(BranchReference branch, string directory, CancellationToken ct = default);
    Task<CollectedChanges> CollectChangesAsync(BranchReference branch, string baseRevision, string directory, CancellationToken ct = default);
    Task<DeliverResult> DeliverAsync(BranchReference branch, string baseRevision, string directory, string target, string commitMessage, string deliveryKey, Func<CancellationToken, Task>? revalidateBeforePush = null, CancellationToken ct = default);
    Task<DeliverResult> InspectDeliveryAsync(BranchReference branch, string directory, string target, string deliveryKey, CancellationToken ct = default);
}
