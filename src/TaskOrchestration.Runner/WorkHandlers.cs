using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Acp;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Runner;

public sealed record HandlerResult(WorkItemStatus Status, JsonElement Result, ApiError? Error, bool ProcessExitConfirmed);
public interface IWorkHandler
{
    WorkItemKind Kind { get; }
    Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct);
}
// M2 repository implementations use the same lease/capacity dispatcher as probes.
public interface IBranchQueryHandler : IWorkHandler;

public sealed class AgentProbeHandler(IProcessHost host, StoragePaths paths) : IWorkHandler
{
    public WorkItemKind Kind => WorkItemKind.ProbeAgent;
    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var profile = work.Work.Payload.Deserialize<AgentProbeWork>(ContractJson.Create())?.Agent ?? throw new InvalidDataException("Probe payload has no Agent profile.");
        var cwd = Directory.CreateDirectory(Path.Combine(paths.Root, "runner", "probes", work.Work.Id.ToString("N"))).FullName;
        AcpAgentClient? client = null;
        HandlerResult result;
        try
        {
            ct.ThrowIfCancellationRequested();
            client = new(host, new(profile.Executable, profile.Arguments, cwd, profile.Environment), profile.PermissionPolicy,
                TimeSpan.FromSeconds(work.SettingsSnapshot.AgentStartupTimeoutSeconds), TimeSpan.FromSeconds(work.SettingsSnapshot.CancellationGraceSeconds));
            await processStarted(client.ProcessIdentity);
            var capability = await client.InitializeAsync(ct);
            result = new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(capability, ContractJson.Create()), null, false);
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            var code = cancelled ? "work_cancelled" : ex is OperationCanceledException ? "agent_start_timeout" : ex is FileNotFoundException or System.ComponentModel.Win32Exception ? "agent_start_failed" : "acp_probe_failed";
            result = new(cancelled ? WorkItemStatus.Cancelled : WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }), Error(code, ex.Message), false);
        }
        try
        {
            if (client is not null) await client.DisposeAsync();
            result = result with { ProcessExitConfirmed = true };
        }
        catch (Exception ex) { result = result with { Status = WorkItemStatus.Failed, Error = Error("process_exit_unconfirmed", ex.Message) }; }
        return result;
    }
    private static ApiError Error(string code, string message) => new("about:blank", code, 500, code, message, Guid.NewGuid().ToString("N"));
}
