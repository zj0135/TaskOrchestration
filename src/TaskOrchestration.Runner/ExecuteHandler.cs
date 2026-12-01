using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Acp;
using TaskOrchestration.Infrastructure.Artifacts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Runner;

public sealed class ExecuteHandler(IProcessHost host, StoragePaths paths, RepositoryOptions repoOptions,
    RunnerState state, RunnerApiClient api) : IWorkHandler
{
    public WorkItemKind Kind => WorkItemKind.Execute;

    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var payload = work.Work.Payload.Deserialize<ExecuteWork>(ContractJson.Create())
            ?? throw new InvalidDataException("Missing execute payload.");
        var runId = work.Work.RunId ?? throw new InvalidDataException("Execute work requires RunId.");
        var task = payload.Task;
        var project = payload.Project;
        var worker = payload.WorkerAgent;

        var command = new RepositoryCommand(host, processStarted);
        IRepositoryAdapter adapter = project.RepositoryType == RepositoryType.Git
            ? new GitRepositoryAdapter(command, repoOptions)
            : new SvnRepositoryAdapter(command, repoOptions);

        var pump = new AcpSessionPump(work, state);
        WorkspaceReservationDto? reservation = null;
        WorkspaceHandle? handle = null;
        AcpAgentClient? client = null;
        Task drain = Task.CompletedTask;
        using var drainStop = new CancellationTokenSource();
        var processExitConfirmed = true;
        var activeWatch = new Stopwatch();
        var consumedInputIds = new HashSet<Guid>();
        var generation = payload.ExistingGeneration ?? Math.Max(1, work.Work.Generation);
        var baseRevision = payload.ExistingBaseRevision ?? "";
        string? sessionId = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(baseRevision))
                baseRevision = await adapter.ResolveAsync(task.SourceBranch, ct);

            var contextMarkdown = BuildContextMarkdown(payload);
            reservation = await api.ReserveWorkspaceAsync(
                new(work.Lease, task.Id, runId, generation, project, task.SourceBranch, baseRevision, contextMarkdown), ct);

            var attachmentFiles = new List<string>();
            if (payload.Attachments.Length > 0)
            {
                var attachDir = Path.Combine(paths.Workspaces, task.Id.ToString("N"), $"g{generation}", "context", "attachments");
                foreach (var att in payload.Attachments)
                {
                    var localPath = Path.Combine(attachDir, $"{att.Id:N}-{Path.GetFileName(att.Name)}");
                    await api.DownloadAttachmentAsync(att.Id, localPath, ct);
                    attachmentFiles.Add(localPath);
                }
            }

            var manager = new WorkspaceManager(paths, adapter, command);
            handle = await manager.PrepareAsync(
                new(task.Id, runId, generation, project, task.SourceBranch, baseRevision, contextMarkdown),
                (type, data) => pump.AppendAsync(type, data), ct);

            if (payload.RestoreFromArtifactId is { } restoreId && payload.ExistingWorkspaceId is null)
            {
                await RestoreWorkspaceFromArtifactAsync(restoreId, handle.CodePath, project, command, ct);
                await pump.AppendAsync("workspace.restored_from_artifact", new { artifactId = restoreId, generation });
            }

            var checkout = handle.Manifest.Checkout!;
            await api.ReportWorkspacePreparedAsync(reservation.WorkspaceId, new(work.Lease, task.Id, runId, generation,
                project.Version, baseRevision, task.SourceBranch, handle.Manifest.State,
                new(checkout.Branch, checkout.Revision, checkout.TaskBranch,
                    checkout.Dependencies.Select(d => new WorkspaceDependencyDto(d.Path, d.Location, d.Revision)).ToArray()),
                handle.Manifest.UpdatedAtUtc), ct);

            await api.UpdateRunStateAsync(runId, new(work.Lease, null, RunStatus.Running, payload.PreviousActiveElapsedMilliseconds, reservation.WorkspaceId, baseRevision), ct);

            var remainingMs = Math.Max(0L, work.SettingsSnapshot.RunTimeoutMinutes * 60_000L - payload.PreviousActiveElapsedMilliseconds);
            if (remainingMs <= 0)
                throw new RepositoryException("run_timeout", "单次运行活跃处理超时。");

            using var activeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            activeStop.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));

            activeWatch.Start();
            client = new AcpAgentClient(host, new(worker.Executable, worker.Arguments, handle.CodePath, worker.Environment),
                worker.PermissionPolicy,
                TimeSpan.FromSeconds(work.SettingsSnapshot.AgentStartupTimeoutSeconds),
                TimeSpan.FromSeconds(work.SettingsSnapshot.CancellationGraceSeconds));
            processExitConfirmed = false;
            await processStarted(client.ProcessIdentity);
            await client.InitializeAsync(activeStop.Token);

            var resumedSession = false;
            if (!string.IsNullOrWhiteSpace(payload.PreviousSessionId) && client.Capabilities?.LoadSession == true)
            {
                await client.LoadSessionAsync(payload.PreviousSessionId, handle.CodePath, activeStop.Token);
                sessionId = payload.PreviousSessionId;
                resumedSession = true;
            }
            else
            {
                sessionId = await client.CreateSessionAsync(handle.CodePath, activeStop.Token);
            }

            await api.UpdateRunStateAsync(runId, new(work.Lease, sessionId, RunStatus.Running,
                payload.PreviousActiveElapsedMilliseconds + activeWatch.ElapsedMilliseconds, reservation.WorkspaceId, baseRevision), activeStop.Token);

            drain = pump.DrainAsync(client, drainStop.Token);

            var initialInputs = payload.PendingInputs.Concat(payload.UncertainInputs ?? []).DistinctBy(x => x.Id).ToArray();
            var initialPrompt = BuildInitialPrompt(payload, handle, attachmentFiles, resumedSession);
            await SendTurnAsync(client, sessionId, pump, work, initialInputs, initialPrompt, consumedInputIds, activeStop.Token);
            task = task with { RequirementVersion = Math.Max(task.RequirementVersion, initialInputs.Select(x => x.RequirementVersion).DefaultIfEmpty(0).Max()) };

            var correctionAttempts = 0;
            while (true)
            {
                activeStop.Token.ThrowIfCancellationRequested();
                WorkControlDto control;
                try
                {
                    control = await api.ControlAsync(work.Lease, activeStop.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !activeStop.IsCancellationRequested)
                {
                    control = new(true, false, null, []);
                }
                if (!control.LeaseValid || control.CancellationRequested)
                    throw new OperationCanceledException(activeStop.Token);

                var newlyArrived = control.PendingInputs.Where(x => !consumedInputIds.Contains(x.Id)).ToArray();
                if (newlyArrived.Length > 0)
                {
                    var followUp = BuildSupplementPrompt(newlyArrived);
                    await SendTurnAsync(client, sessionId, pump, work, newlyArrived, followUp, consumedInputIds, activeStop.Token);
                    task = task with { RequirementVersion = Math.Max(task.RequirementVersion, newlyArrived.Max(x => x.RequirementVersion)) };
                    correctionAttempts = 0;
                    continue;
                }

                var raw = pump.CurrentTurnText();
                if (TryParseReport(raw, out var report, out var parseError))
                {
                    activeWatch.Stop();
                    var totalElapsed = payload.PreviousActiveElapsedMilliseconds + activeWatch.ElapsedMilliseconds;
                    var outcome = report!.Outcome.Equals("waiting_input", StringComparison.OrdinalIgnoreCase)
                        ? ExecuteOutcome.WaitingInput
                        : report.Outcome.Equals("failed", StringComparison.OrdinalIgnoreCase)
                            ? ExecuteOutcome.Failed
                            : ExecuteOutcome.ReadyForValidation;

                    Guid? artifactId = null;
                    if (outcome == ExecuteOutcome.ReadyForValidation)
                    {
                        var collected = await adapter.CollectChangesAsync(task.SourceBranch, baseRevision, handle.CodePath, activeStop.Token);
                        var newId = Guid.NewGuid();
                        var tempDir = Path.Combine(paths.Root, "runner", "tmp-artifacts");
                        var (zipPath, sha, len, manifest) = await ArtifactPackage.CreateChangeSetZipAsync(
                            newId, task.Id, runId, task.RequirementVersion, report.Summary, collected, tempDir, activeStop.Token);
                        try
                        {
                            var uploaded = await api.UploadArtifactAsync(work.Lease, task.Id, runId, ArtifactKind.ChangeSet,
                                task.RequirementVersion, collected.CurrentRevision ?? baseRevision,
                                $"{task.DisplayNumber}-v{task.RequirementVersion}-changes.zip", "application/zip",
                                sha, len, zipPath, activeStop.Token);
                            artifactId = uploaded.Id;
                            await pump.AppendAsync("artifact.collected", new { artifactId = uploaded.Id, fileCount = manifest.Files.Length, added = manifest.AddedLines, deleted = manifest.DeletedLines });
                        }
                        finally { if (File.Exists(zipPath)) File.Delete(zipPath); }
                    }

                    var result = new ExecuteResult(outcome, report.Summary, report.Question, sessionId,
                        reservation.WorkspaceId, generation, baseRevision, totalElapsed, report, artifactId, task.RequirementVersion);
                    if (outcome != ExecuteOutcome.ReadyForValidation)
                        await WriteHandoffAsync(task.Id, generation, outcome.ToString(), report.Summary, report.Question, report.Blockers);
                    return await CompleteCleanupAsync(client, drainStop, drain, handle, reservation, work, runId,
                        new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(result, ContractJson.Create()), null, false),
                        () => processExitConfirmed = true, processExitConfirmed);
                }

                if (correctionAttempts >= 2)
                {
                    activeWatch.Stop();
                    var totalElapsed = payload.PreviousActiveElapsedMilliseconds + activeWatch.ElapsedMilliseconds;
                    var failResult = new ExecuteResult(ExecuteOutcome.Failed, $"实施 Agent 未返回合法执行报告：{parseError}", null,
                        sessionId, reservation.WorkspaceId, generation, baseRevision, totalElapsed, null, RequirementVersion: task.RequirementVersion);
                    await WriteHandoffAsync(task.Id, generation, "Failed", failResult.Summary!, null, [parseError ?? "missing_execution_report"]);
                    return await CompleteCleanupAsync(client, drainStop, drain, handle, reservation, work, runId,
                        new(WorkItemStatus.Failed, JsonSerializer.SerializeToElement(failResult, ContractJson.Create()),
                            Error("missing_execution_report", $"实施 Agent 未按约定提交结构化执行报告：{parseError}"), false),
                        () => processExitConfirmed = true, processExitConfirmed);
                }

                correctionAttempts++;
                var reminder = $"你上一轮回复尚未包含合法的结构化执行报告（{parseError}）。请检查当前修改后，仅输出一个 JSON 对象，包含 outcome（\"ready\" | \"waiting_input\" | \"failed\"）、summary、artifacts、validation、blockers，以及（仅当 waiting_input 时）question。";
                await SendTurnAsync(client, sessionId, pump, work, [], reminder, consumedInputIds, activeStop.Token);
            }
        }
        catch (Exception ex)
        {
            activeWatch.Stop();
            var totalElapsed = payload.PreviousActiveElapsedMilliseconds + activeWatch.ElapsedMilliseconds;
            var cancelled = ct.IsCancellationRequested;
            var code = cancelled ? "work_cancelled"
                : ex is OperationCanceledException ? "run_timeout"
                : ex is RepositoryException repo ? repo.Code
                : ex is FileNotFoundException or System.ComponentModel.Win32Exception ? "agent_start_failed"
                : "execute_failed";
            if (client is null) processExitConfirmed = command.ProcessExitConfirmed;
            try { await WriteHandoffAsync(task.Id, generation, cancelled ? "Cancelled" : "Interrupted", ex.Message, null, [code]); } catch { }
            var partial = new ExecuteResult(ExecuteOutcome.Failed, ex.Message, null, sessionId, reservation?.WorkspaceId, generation, baseRevision, totalElapsed, null, RequirementVersion: task.RequirementVersion);
            var outcome = new HandlerResult(cancelled ? WorkItemStatus.Cancelled : WorkItemStatus.Failed,
                JsonSerializer.SerializeToElement(partial, ContractJson.Create()), cancelled ? null : Error(code, ex.Message), processExitConfirmed);
            return await CompleteCleanupAsync(client, drainStop, drain, handle, reservation, work, runId, outcome, () => processExitConfirmed = true, processExitConfirmed);
        }
    }

    private async Task SendTurnAsync(AcpAgentClient client, string sessionId, AcpSessionPump pump, ClaimedWorkDto work,
        TaskInputDto[] inputs, string promptText, HashSet<Guid> consumedInputIds, CancellationToken ct)
    {
        foreach (var input in inputs)
        {
            consumedInputIds.Add(input.Id);
            await api.AcknowledgeInputAsync(work.Work.Id, new(work.Lease, input.Id, InputDeliveryStatus.Sent), ct);
        }
        pump.ResetTurn();
        try
        {
            await client.PromptAsync(sessionId, promptText, ct);
        }
        catch
        {
            foreach (var input in inputs)
                try { await api.AcknowledgeInputAsync(work.Work.Id, new(work.Lease, input.Id, InputDeliveryStatus.Uncertain), CancellationToken.None); } catch { }
            throw;
        }
        await pump.FlushTurnMessagesAsync(client);
        foreach (var input in inputs)
            try { await api.AcknowledgeInputAsync(work.Work.Id, new(work.Lease, input.Id, InputDeliveryStatus.Acknowledged), ct); } catch { }
    }

    private async Task RestoreWorkspaceFromArtifactAsync(Guid artifactId, string codePath, ProjectDto project, RepositoryCommand command, CancellationToken ct)
    {
        var tempDir = Path.Combine(paths.Root, "runner", "tmp-restore", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "artifact.zip");
        var extractDir = Path.Combine(tempDir, "extracted");
        try
        {
            await api.DownloadArtifactAsync(artifactId, zipPath, ct);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            var manifest = JsonSerializer.Deserialize<ArtifactManifest>(
                await File.ReadAllTextAsync(Path.Combine(extractDir, "manifest.json"), ct), ContractJson.Create())
                ?? throw new RepositoryException("artifact_restore_failed", "成果清单损坏，无法恢复工作区。");

            foreach (var file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(file.PreviousPath) && file.Kind == ChangeKind.Renamed)
                {
                    var prevTarget = Path.Combine(codePath, file.PreviousPath.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(prevTarget))
                    {
                        if (project.RepositoryType == RepositoryType.Svn)
                            await command.RunAsync(new(repoOptions.SvnExecutable, ["--non-interactive", "delete", "--force", "--", prevTarget], codePath), repoOptions.CommandTimeoutSeconds, ct);
                        else
                            File.Delete(prevTarget);
                    }
                }

                var target = Path.Combine(codePath, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (file.Kind == ChangeKind.Deleted)
                {
                    if (File.Exists(target))
                    {
                        if (project.RepositoryType == RepositoryType.Svn)
                            await command.RunAsync(new(repoOptions.SvnExecutable, ["--non-interactive", "delete", "--force", "--", target], codePath), repoOptions.CommandTimeoutSeconds, ct);
                        else
                            File.Delete(target);
                    }
                    continue;
                }

                var afterBin = Path.Combine(extractDir, "files", file.FileId.ToString("N"), "after.bin");
                if (File.Exists(afterBin))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await File.WriteAllBytesAsync(target, await File.ReadAllBytesAsync(afterBin, ct), ct);
                    if (project.RepositoryType == RepositoryType.Svn && file.Kind is ChangeKind.Added or ChangeKind.Copied or ChangeKind.Renamed)
                        await command.RunAsync(new(repoOptions.SvnExecutable, ["--non-interactive", "add", "--force", "--parents", "--", target], codePath), repoOptions.CommandTimeoutSeconds, ct);
                }
                if (project.RepositoryType == RepositoryType.Svn && file.HasPropertyChanges)
                {
                    foreach (var name in file.BeforeProperties.Keys.Except(file.AfterProperties.Keys, StringComparer.Ordinal))
                        await command.CheckedAsync(repoOptions.SvnExecutable, ["--non-interactive", "propdel", name, "--", target], codePath, repoOptions.CommandTimeoutSeconds, ct);
                    foreach (var kv in file.AfterProperties)
                        await command.CheckedAsync(repoOptions.SvnExecutable, ["--non-interactive", "propset", kv.Key, kv.Value, "--", target], codePath, repoOptions.CommandTimeoutSeconds, ct);
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private async Task WriteHandoffAsync(Guid taskId, int generation, string status, string summary, string? question, string[] blockers)
    {
        var dir = Directory.CreateDirectory(Path.Combine(paths.Workspaces, taskId.ToString("N"), $"g{generation}", "handoff")).FullName;
        var payload = new { taskId, generation, status, summary, question, blockers, updatedAtUtc = DateTimeOffset.UtcNow };
        await WorkspaceManager.WriteAtomicAsync(Path.Combine(dir, "latest.json"), payload, CancellationToken.None);
        var md = $"# Handoff ({status})\n\n- Task: `{taskId}` (Generation g{generation})\n- Time: {payload.updatedAtUtc:O}\n\n## Summary\n{summary}\n" +
                 (string.IsNullOrWhiteSpace(question) ? "" : $"\n## Open Question\n{question}\n") +
                 (blockers.Length > 0 ? $"\n## Blockers\n{string.Join('\n', blockers.Select(b => "- " + b))}\n" : "");
        await File.WriteAllTextAsync(Path.Combine(dir, "summary.md"), md, new UTF8Encoding(false), CancellationToken.None);
    }

    private async Task<HandlerResult> CompleteCleanupAsync(AcpAgentClient? client, CancellationTokenSource drainStop, Task drain,
        WorkspaceHandle? handle, WorkspaceReservationDto? reservation, ClaimedWorkDto work, Guid runId,
        HandlerResult result, Action markExited, bool currentConfirmed)
    {
        await drainStop.CancelAsync();
        var confirmed = currentConfirmed;
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync();
                markExited();
                confirmed = true;
                result = result with { ProcessExitConfirmed = true };
            }
            catch (Exception ex)
            {
                confirmed = false;
                result = result with { Status = WorkItemStatus.Failed, Error = Error("process_exit_unconfirmed", ex.Message), ProcessExitConfirmed = false };
            }
        }
        try { await drain; } catch { }

        if (handle is not null)
        {
            if (confirmed) await handle.ReleaseAsync(true, CancellationToken.None);
            else await handle.DisposeAsync();
        }
        if (confirmed && reservation is not null)
        {
            try { await api.ReleaseWorkspaceAsync(reservation.WorkspaceId, new(work.Lease, runId, true), CancellationToken.None); }
            catch { }
        }
        return result;
    }

    public static bool TryParseReport(string raw, out ExecutionReportDto? report, out string? error)
    {
        report = null;
        var json = AcpSessionPump.ExtractJsonObject(raw);
        if (json is null) { error = "未找到合法 JSON 执行报告。"; return false; }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("outcome", out var outProp) || outProp.ValueKind != JsonValueKind.String)
        { error = "缺少 outcome 字段。"; return false; }
        var outcome = outProp.GetString()!.Trim();
        if (outcome is not ("ready" or "waiting_input" or "failed"))
        { error = "outcome 必须为 ready、waiting_input 或 failed。"; return false; }
        var summary = root.TryGetProperty("summary", out var sumProp) && sumProp.ValueKind == JsonValueKind.String ? sumProp.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(summary))
        { error = "缺少 summary 摘要。"; return false; }
        var question = root.TryGetProperty("question", out var qProp) && qProp.ValueKind == JsonValueKind.String ? qProp.GetString()?.Trim() : null;
        if (outcome == "waiting_input" && string.IsNullOrWhiteSpace(question))
        { error = "outcome 为 waiting_input 时必须提供 question。"; return false; }

        static string[] ReadList(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array) return [];
            return prop.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
        }

        report = new(outcome, summary!, ReadList(root, "artifacts"), ReadList(root, "validation"), ReadList(root, "blockers"), question);
        error = null;
        return true;
    }

    private static string BuildContextMarkdown(ExecuteWork payload)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {payload.Task.DisplayNumber}: {payload.Task.Title}");
        sb.AppendLine($"- 项目：{payload.Project.Name} ({payload.Project.RepositoryType})");
        sb.AppendLine($"- 分支：{payload.Task.SourceBranch.DisplayName} ({payload.Task.SourceBranch.Key})");
        sb.AppendLine($"- 需求版本：v{payload.Task.RequirementVersion}");
        sb.AppendLine();
        sb.AppendLine("## 需求描述");
        sb.AppendLine(payload.Task.Description);
        sb.AppendLine();
        sb.AppendLine("## 验收条件");
        sb.AppendLine(payload.Task.AcceptanceCriteria);
        if (!string.IsNullOrWhiteSpace(payload.Project.Instructions))
        {
            sb.AppendLine();
            sb.AppendLine("## 项目约定");
            sb.AppendLine(payload.Project.Instructions);
        }
        return sb.ToString();
    }

    private static string BuildInitialPrompt(ExecuteWork payload, WorkspaceHandle handle, List<string> attachmentFiles, bool resumedSession)
    {
        var sb = new StringBuilder();
        if (resumedSession)
        {
            sb.AppendLine("你正在恢复同一任务的工作区与会话。");
        }
        else
        {
            sb.AppendLine($"你是 TaskOrchestration 平台的实施 Agent（{payload.WorkerAgent.Name}）。请在当前工作目录（{handle.CodePath}）完成以下开发任务。");
            if (!string.IsNullOrWhiteSpace(payload.WorkerAgent.Instructions))
                sb.AppendLine($"\n## 角色指令\n{payload.WorkerAgent.Instructions}");
            sb.AppendLine($"\n## 项目说明\n- 项目：{payload.Project.Name} ({payload.Project.RepositoryType})\n- 源分支：{payload.Task.SourceBranch.DisplayName} ({payload.Task.SourceBranch.Key})");
            if (!string.IsNullOrWhiteSpace(payload.Project.Instructions))
                sb.AppendLine($"- 项目开发约定：\n{payload.Project.Instructions}");
            sb.AppendLine($"\n## 任务需求 ({payload.Task.DisplayNumber}, 需求版本 v{payload.Task.RequirementVersion})");
            sb.AppendLine($"标题：{payload.Task.Title}\n\n描述：\n{payload.Task.Description}\n\n验收条件：\n{payload.Task.AcceptanceCriteria}");
            if (attachmentFiles.Count > 0)
            {
                sb.AppendLine("\n## 已下载到工作区上下文目录的附件");
                foreach (var file in attachmentFiles) sb.AppendLine($"- {file}");
            }
        }
        if (payload.PendingInputs.Length > 0)
        {
            sb.AppendLine("\n## 补充要求 / 澄清回答");
            foreach (var input in payload.PendingInputs)
                sb.AppendLine($"- [{input.Kind} | 需求 v{input.RequirementVersion}] {input.Content}");
        }
        if (payload.UncertainInputNotes is { Length: > 0 })
        {
            sb.AppendLine("\n## 待核实的早期输入（通信中断期间投递状态不确定）");
            sb.AppendLine("以下输入上次投递期间连接曾中断，请先检查会话记录与当前工作区文件确认是否已执行，切勿重复执行有副作用的外部操作：");
            foreach (var note in payload.UncertainInputNotes)
                sb.AppendLine($"- {note}");
        }
        if (!string.IsNullOrWhiteSpace(payload.HandoffSummary))
        {
            sb.AppendLine($"\n## 上次执行交接说明\n{payload.HandoffSummary}");
        }
        sb.AppendLine("\n## 完成与报告约定（必须遵守）");
        sb.AppendLine("完成工作后，请在回复末尾输出一个严格 JSON 对象（不要修改无关目录）：");
        sb.AppendLine("```json\n{\n  \"outcome\": \"ready | waiting_input | failed\",\n  \"summary\": \"完成情况或失败原因摘要\",\n  \"artifacts\": [\"修改的文件列表\"],\n  \"validation\": [\"实际执行的检查或未执行说明\"],\n  \"blockers\": [\"阻塞项（如有）\"],\n  \"question\": \"仅当 outcome 为 waiting_input 时填写需要用户回答的问题\"\n}\n```");
        return sb.ToString();
    }

    private static string BuildSupplementPrompt(TaskInputDto[] inputs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("用户在任务执行期间发送了新的补充要求或说明，请基于当前工作区继续处理并在末尾重新输出完整的结构化 JSON 执行报告：");
        foreach (var input in inputs)
            sb.AppendLine($"- [{input.Kind} | 需求 v{input.RequirementVersion}] {input.Content}");
        return sb.ToString();
    }

    private static ApiError Error(string code, string message) => new("about:blank", code, 500, code, message, Guid.NewGuid().ToString("N"));
}
