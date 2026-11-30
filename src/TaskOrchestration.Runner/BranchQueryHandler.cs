using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Repositories;

namespace TaskOrchestration.Runner;

public sealed class BranchQueryHandler(IProcessHost host, RepositoryOptions options) : IBranchQueryHandler
{
    public WorkItemKind Kind => WorkItemKind.QueryBranches;
    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var command = new RepositoryCommand(host, processStarted);
        try
        {
            var project = work.Work.Payload.Deserialize<BranchQueryWork>(ContractJson.Create())?.Project ?? throw new InvalidDataException("Missing project.");
            IRepositoryAdapter adapter = project.RepositoryType == RepositoryType.Git ? new GitRepositoryAdapter(command, options) : new SvnRepositoryAdapter(command, options);
            var branches = await adapter.ListBranchesAsync(project, ct);
            var result = new BranchListDto(project.Id, project.Version, branches, DateTimeOffset.UtcNow, work.Work.Id);
            return new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(result, ContractJson.Create()), null, command.ProcessExitConfirmed);
        }
        catch (Exception ex)
        {
            var code = ct.IsCancellationRequested ? "work_cancelled" : ex is RepositoryException repository ? repository.Code : "repository_query_failed";
            return new(ct.IsCancellationRequested ? WorkItemStatus.Cancelled : WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }),
                new("about:blank", code, 500, code, ex.Message, Guid.NewGuid().ToString("N")), command.ProcessExitConfirmed);
        }
    }
}
