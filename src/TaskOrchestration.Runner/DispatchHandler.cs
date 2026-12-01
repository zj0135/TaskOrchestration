using System.Text;
using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Acp;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Runner;

public sealed class DispatchHandler(IProcessHost host, StoragePaths paths, RunnerState state, RunnerApiClient api) : IWorkHandler
{
    public WorkItemKind Kind => WorkItemKind.Dispatch;

    public async Task<HandlerResult> ExecuteAsync(ClaimedWorkDto work, Func<ProcessIdentity, Task> processStarted, CancellationToken ct)
    {
        var payload = work.Work.Payload.Deserialize<DispatchWork>(ContractJson.Create())
            ?? throw new InvalidDataException("Missing dispatch payload.");
        if (payload.CandidateWorkers.Length == 0)
            return new(WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }),
                Error("no_candidate_workers", "没有可用的实施 Agent 候选配置，请先配置并启用实施 Agent。"), true);

        var cwd = Directory.CreateDirectory(Path.Combine(paths.Root, "runner", "dispatch", work.Work.Id.ToString("N"))).FullName;
        var pump = new AcpSessionPump(work, state);
        AcpAgentClient? client = null;
        Task drain = Task.CompletedTask;
        using var drainStop = new CancellationTokenSource();
        var processExitConfirmed = true;

        try
        {
            ct.ThrowIfCancellationRequested();
            var agent = payload.DispatcherAgent;
            client = new AcpAgentClient(host, new(agent.Executable, agent.Arguments, cwd, agent.Environment),
                agent.PermissionPolicy,
                TimeSpan.FromSeconds(work.SettingsSnapshot.AgentStartupTimeoutSeconds),
                TimeSpan.FromSeconds(work.SettingsSnapshot.CancellationGraceSeconds));
            processExitConfirmed = false;
            await processStarted(client.ProcessIdentity);
            await client.InitializeAsync(ct);
            var sessionId = await client.CreateSessionAsync(cwd, ct);
            if (work.Work.RunId is { } runId)
                await api.UpdateRunStateAsync(runId, new(work.Lease, sessionId, RunStatus.Running, null, null, null), ct);

            drain = pump.DrainAsync(client, drainStop.Token);
            var prompt = BuildPrompt(payload);
            var consumedInputs = payload.Inputs.Where(x => x.DeliveryStatus != InputDeliveryStatus.Acknowledged).ToArray();
            foreach (var input in consumedInputs)
                await api.AcknowledgeInputAsync(work.Work.Id, new(work.Lease, input.Id, InputDeliveryStatus.Sent), ct);
            string? validationError = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                pump.ResetTurn();
                var candidatesSummary = string.Join(", ", payload.CandidateWorkers.Select(w => $"{w.Name}={w.Id}"));
                var textToSend = attempt == 0 ? prompt :
                    $"你上一轮的输出不符合格式或候选范围校验：{validationError}\n候选：{candidatesSummary}\n请仅输出严格符合要求的一个 JSON 对象：要么是 {{\"agentProfileId\":\"<候选UUID>\",\"reason\":\"<分配理由>\"}}，要么是 {{\"question\":\"<澄清问题>\"}}。";
                await client.PromptAsync(sessionId, textToSend, ct);
                await pump.FlushTurnMessagesAsync(client);
                foreach (var input in consumedInputs)
                    await api.AcknowledgeInputAsync(work.Work.Id, new(work.Lease, input.Id, InputDeliveryStatus.Acknowledged), ct);

                var raw = pump.CurrentTurnText();
                if (TryValidateDecision(raw, payload.CandidateWorkers, out var decision, out validationError))
                {
                    var result = decision! with { SessionId = sessionId, RawOutput = raw };
                    return await FinalizeAsync(client, drainStop, drain,
                        new(WorkItemStatus.Succeeded, JsonSerializer.SerializeToElement(result, ContractJson.Create()), null, false),
                        () => processExitConfirmed = true);
                }
            }

            return await FinalizeAsync(client, drainStop, drain,
                new(WorkItemStatus.Failed, JsonSerializer.SerializeToElement(new { }),
                    Error("dispatch_invalid_output", $"分配 Agent 多次返回无效决策：{validationError}"), false),
                () => processExitConfirmed = true);
        }
        catch (Exception ex)
        {
            var cancelled = ct.IsCancellationRequested;
            var code = cancelled ? "work_cancelled" : ex is FileNotFoundException or System.ComponentModel.Win32Exception ? "agent_start_failed" : "dispatch_failed";
            var outcome = new HandlerResult(cancelled ? WorkItemStatus.Cancelled : WorkItemStatus.Failed,
                JsonSerializer.SerializeToElement(new { }), cancelled ? null : Error(code, ex.Message), processExitConfirmed);
            return await FinalizeAsync(client, drainStop, drain, outcome, () => processExitConfirmed = true);
        }
    }

    private static async Task<HandlerResult> FinalizeAsync(AcpAgentClient? client, CancellationTokenSource drainStop, Task drain,
        HandlerResult result, Action markExited)
    {
        await drainStop.CancelAsync();
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync();
                markExited();
                result = result with { ProcessExitConfirmed = true };
            }
            catch (Exception ex)
            {
                result = result with { Status = WorkItemStatus.Failed, Error = Error("process_exit_unconfirmed", ex.Message), ProcessExitConfirmed = false };
            }
        }
        try { await drain; } catch { }
        return result;
    }

    private static bool TryValidateDecision(string raw, AgentProfileDto[] candidates, out DispatchResult? result, out string? error)
    {
        result = null;
        var json = AcpSessionPump.ExtractJsonObject(raw);
        if (json is null) { error = "未找到合法 JSON 对象。"; return false; }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(q.GetString()))
        {
            result = new(null, null, q.GetString()!.Trim(), null, null);
            error = null;
            return true;
        }
        if (!root.TryGetProperty("agentProfileId", out var idProp) || idProp.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(idProp.GetString(), out var selectedId))
        {
            error = "缺少有效的 agentProfileId 或 question 字段。";
            return false;
        }
        if (!candidates.Any(c => c.Id == selectedId))
        {
            error = $"agentProfileId '{selectedId}' 不在有效候选实施 Agent 列表中。";
            return false;
        }
        var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(reason))
        {
            error = "选择 agentProfileId 时必须提供 reason 说明分配理由。";
            return false;
        }
        result = new(selectedId, reason, null, null, null);
        error = null;
        return true;
    }

    private static string BuildPrompt(DispatchWork payload)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是 TaskOrchestration 平台的任务分配 Agent。请根据以下项目说明、任务需求、验收条件和候选实施 Agent 列表，选择最合适的实施 Agent；如果需求存在关键缺失导致无法分配，请提出一个明确的澄清问题。");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(payload.DispatcherAgent.Instructions))
            sb.AppendLine($"## 角色指令\n{payload.DispatcherAgent.Instructions}\n");
        sb.AppendLine($"## 项目信息\n- 项目名称：{payload.Project.Name}\n- 仓库类型：{payload.Project.RepositoryType}\n- 分支：{payload.Task.SourceBranch.DisplayName} ({payload.Task.SourceBranch.Key})");
        if (!string.IsNullOrWhiteSpace(payload.Project.Description)) sb.AppendLine($"- 项目描述：{payload.Project.Description}");
        if (!string.IsNullOrWhiteSpace(payload.Project.Instructions)) sb.AppendLine($"- 项目约定：{payload.Project.Instructions}");
        sb.AppendLine();
        sb.AppendLine($"## 任务需求 ({payload.Task.DisplayNumber}, v{payload.Task.RequirementVersion})\n标题：{payload.Task.Title}\n描述：\n{payload.Task.Description}\n\n验收条件：\n{payload.Task.AcceptanceCriteria}");
        if (payload.Inputs.Length > 0)
        {
            sb.AppendLine("\n## 补充说明与澄清回答");
            foreach (var input in payload.Inputs) sb.AppendLine($"- [{input.Kind}] {input.Content}");
        }
        if (payload.Attachments.Length > 0)
        {
            sb.AppendLine("\n## 任务附件");
            foreach (var att in payload.Attachments) sb.AppendLine($"- {att.Name} ({att.ContentType}, {att.LengthBytes} bytes)");
        }
        sb.AppendLine("\n## 候选实施 Agent");
        foreach (var worker in payload.CandidateWorkers)
            sb.AppendLine($"- ID: {worker.Id}\n  名称: {worker.Name}\n  能力描述: {worker.CapabilityDescription}\n  能力标签: {string.Join(", ", worker.CapabilityTags)}");
        sb.AppendLine("\n## 输出格式（必须严格遵守）");
        sb.AppendLine("请只返回一个 JSON 对象（不要修改任何文件）：");
        sb.AppendLine("1. 若可分配：{\"agentProfileId\":\"<候选Agent的UUID>\",\"reason\":\"<简洁明确的分配理由>\"}");
        sb.AppendLine("2. 若无法分配需澄清：{\"question\":\"<向用户提出的一条明确问题>\"}");
        return sb.ToString();
    }

    private static ApiError Error(string code, string message) => new("about:blank", code, 500, code, message, Guid.NewGuid().ToString("N"));
}
