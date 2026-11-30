using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Runner;

public sealed class ValidateHandler(IProcessHost host, StoragePaths paths, RepositoryOptions repoOptions,
    RunnerState state, RunnerApiClient api) : IWorkHandler
{
    public WorkItemKind Kind => WorkItemKind.Validate;

    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var payload = work.Work.Payload.Deserialize<ValidateWork>(ContractJson.Create())
            ?? throw new InvalidDataException("Missing validate payload.");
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
            if (payload.Project.ValidationCommands.Length == 0)
            {
                var unconfigured = new ValidateResult(payload.ArtifactId, payload.RequirementVersion, false, false, [],
                    ["项目未配置自动验证命令，交付前需要人工确认。"], "项目未配置自动验证命令（待人工确认）。");
                if (work.Work.RunId is { } rid)
                {
                    var art = await ValidationRunner.UploadJsonArtifactAsync(api, work.Lease, paths, payload.TaskId, rid,
                        ArtifactKind.Validation, payload.RequirementVersion, payload.BaseRevision,
                        $"validation-v{payload.RequirementVersion}.json", unconfigured, ct);
                    unconfigured = unconfigured with { ValidationArtifactId = art.Id };
                }
                return new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(unconfigured, ContractJson.Create()), null, true);
            }

            // Re-open the existing Ready workspace for validation.
            var manager = new WorkspaceManager(paths, adapter, command);
            reservation = await api.ReserveWorkspaceAsync(
                new(work.Lease, payload.TaskId, runId, payload.WorkspaceGeneration, payload.Project, payload.Branch, payload.BaseRevision, ""), ct);
            handle = await manager.PrepareAsync(
                new(payload.TaskId, runId, payload.WorkspaceGeneration, payload.Project, payload.Branch, payload.BaseRevision, ""),
                EmitAsync, ct);

            var (configured, passed, results, unverified, summary) = await ValidationRunner.RunAsync(
                payload.Project, handle.CodePath, command, EmitAsync, ct);

            var valResult = new ValidateResult(payload.ArtifactId, payload.RequirementVersion, configured, passed, results, unverified, summary);
            var uploaded = await ValidationRunner.UploadJsonArtifactAsync(api, work.Lease, paths, payload.TaskId, runId,
                ArtifactKind.Validation, payload.RequirementVersion, payload.BaseRevision,
                $"validation-v{payload.RequirementVersion}.json", valResult, ct);
            valResult = valResult with { ValidationArtifactId = uploaded.Id };

            await handle.ReleaseAsync(command.ProcessExitConfirmed, CancellationToken.None);
            await api.ReleaseWorkspaceAsync(reservation.WorkspaceId, new(work.Lease, runId, command.ProcessExitConfirmed), CancellationToken.None);
            released = true;

            return new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(valResult, ContractJson.Create()), null, command.ProcessExitConfirmed);
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            var code = cancelled ? "work_cancelled" : ex is RepositoryException r ? r.Code : "validation_error";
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
}
