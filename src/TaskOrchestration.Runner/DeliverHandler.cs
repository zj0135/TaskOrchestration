using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Runner;

public sealed class DeliverHandler(IProcessHost host, StoragePaths paths, RepositoryOptions repoOptions,
    RunnerState state, RunnerApiClient api) : IWorkHandler
{
    public WorkItemKind Kind => WorkItemKind.Deliver;

    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var payload = work.Work.Payload.Deserialize<DeliverWork>(ContractJson.Create())
            ?? throw new InvalidDataException("Missing deliver payload.");
        var runId = work.Work.RunId ?? Guid.NewGuid();
        var command = new RepositoryCommand(host, processStarted);
        IRepositoryAdapter adapter = payload.Project.RepositoryType == RepositoryType.Git
            ? new GitRepositoryAdapter(command, repoOptions)
            : new SvnRepositoryAdapter(command, repoOptions);

        WorkspaceHandle? handle = null;
        WorkspaceReservationDto? reservation = null;
        var released = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            var manager = new WorkspaceManager(paths, adapter, command);
            reservation = await api.ReserveWorkspaceAsync(
                new(work.Lease, payload.Task.Id, runId, payload.WorkspaceGeneration, payload.Project, payload.Task.SourceBranch, payload.BaseRevision, ""), ct);
            handle = await manager.PrepareAsync(
                new(payload.Task.Id, runId, payload.WorkspaceGeneration, payload.Project, payload.Task.SourceBranch, payload.BaseRevision, ""),
                EmitAsync, ct);

            DeliverResult result;
            if (payload.InspectOnly)
            {
                result = await adapter.InspectDeliveryAsync(payload.Task.SourceBranch, handle.CodePath, payload.Target, payload.DeliveryKey, ct);
            }
            else
            {
                WorkControlDto control;
                try { control = await api.ControlAsync(work.Lease, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    throw new RepositoryException("delivery_paused_api_unreachable", $"API 暂时不可达，已暂停新的远端交付以防状态不一致：{ex.Message}");
                }
                if (!control.LeaseValid)
                    throw new RepositoryException("lease_stale", "交付租约已失效，已阻止潜在的双重推送。");
                if (control.CancellationRequested)
                    throw new OperationCanceledException("任务已请求取消，终止远端交付。");

                var commitMessage = FormatCommitMessage(payload);
                result = await adapter.DeliverAsync(payload.Task.SourceBranch, payload.BaseRevision, handle.CodePath,
                    payload.Target, commitMessage, payload.DeliveryKey, async token =>
                    {
                        var (_, passed, _, _, summary) = await ValidationRunner.RunAsync(payload.Project, handle.CodePath, command, EmitAsync, token);
                        if (!passed) throw new RepositoryException("revalidation_failed", $"集成远端新变更后重新验证失败：{summary}");
                    }, ct);
            }

            if (result.Outcome == DeliveryOutcome.Succeeded)
            {
                var art = await ValidationRunner.UploadJsonArtifactAsync(api, work.Lease, paths, payload.Task.Id, runId,
                    ArtifactKind.Delivery, payload.RequirementVersion, result.Revision ?? payload.BaseRevision,
                    $"delivery-v{payload.RequirementVersion}.json", result, ct);
                result = result with { DeliveryArtifactId = art.Id };
            }

            await handle.ReleaseAsync(command.ProcessExitConfirmed, CancellationToken.None);
            await api.ReleaseWorkspaceAsync(reservation.WorkspaceId, new(work.Lease, runId, command.ProcessExitConfirmed), CancellationToken.None);
            released = true;

            return new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(result, ContractJson.Create()), null, command.ProcessExitConfirmed);
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            var code = cancelled ? "work_cancelled" : ex is RepositoryException r ? r.Code : "delivery_error";
            return new(cancelled ? WorkItemStatus.Cancelled : WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }),
                cancelled ? null : new("about:blank", code, 500, code, ex.Message, Guid.NewGuid().ToString("N")), command.ProcessExitConfirmed);
        }
        finally
        {
            if (handle is not null && !released)
            {
                if (command.ProcessExitConfirmed)
                {
                    await handle.ReleaseAsync(true, CancellationToken.None);
                    if (reservation is not null)
                        try { await api.ReleaseWorkspaceAsync(reservation.WorkspaceId, new(work.Lease, runId, true), CancellationToken.None); } catch { }
                }
                else await handle.DisposeAsync();
            }
        }

        Task EmitAsync(string type, object data) =>
            state.AppendEventAsync(new(Guid.NewGuid(), work.Lease, work.Work.TaskId, work.Work.RunId, type,
                JsonSerializer.SerializeToElement(data, ContractJson.Create()), false, DateTimeOffset.UtcNow));
    }

    private static string FormatCommitMessage(DeliverWork payload)
    {
        var template = payload.Project.DeliverySettings.CommitMessageTemplate;
        var title = template
            .Replace("{taskNumber}", payload.Task.DisplayNumber, StringComparison.Ordinal)
            .Replace("{title}", payload.Task.Title, StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(payload.CompletionSummary) ? title : $"{title}\n\n{payload.CompletionSummary}";
    }
}
