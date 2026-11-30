using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

internal static class TaskProjection
{
    public static TaskDto ToTaskDto(TaskRecord row)
    {
        var actions = TaskPresentation.AllowedActions(row.Status, row.CancellationRequested, row.DeliveryStatus).ToArray();
        return new(row.Id, row.DisplayNumber, row.ProjectId, row.Title, row.Description, row.AcceptanceCriteria,
            JsonData.Read<BranchReference>(row.SourceBranchJson), row.RequirementVersion, row.Status, row.WaitingReason,
            row.SelectedAgentProfileId, row.CurrentRunId, row.CancellationRequested, row.DeliveryStatus,
            TaskPresentation.GetColumn(row.Status), actions, row.Version, row.CreatedAtUtc, row.UpdatedAtUtc);
    }

    public static TaskInputDto ToInputDto(TaskInputRecord row) => new(
        row.Id, row.TaskId, row.OperationId, row.Kind, row.Content, row.RequirementVersion, row.DeliveryStatus, row.CreatedAtUtc);

    public static AttachmentDto ToAttachmentDto(AttachmentRecord row) => new(
        row.Id, row.TaskId, row.Name, row.ContentType, row.LengthBytes.ToString(CultureInfo.InvariantCulture), row.Sha256);

    public static TaskEventDto ToEventDto(TaskEventRecord row) => new(
        row.EventId.ToString(CultureInfo.InvariantCulture), row.SourceEventId, row.TaskId ?? Guid.Empty,
        row.RunId, row.Type, JsonData.Read<JsonElement>(row.PayloadJson), row.IsReplay, row.CreatedAtUtc);

    public static string DisplayStage(TaskRecord task)
    {
        if (task.CancellationRequested) return "正在取消";
        if (task.DeliveryStatus == DeliveryStatus.Uncertain) return "交付待核实";
        return task.Status switch
        {
            TaskStatus.Submitted => string.IsNullOrWhiteSpace(task.WaitingReason) ? "等待分配" : "等待分配配置",
            TaskStatus.Dispatching => "正在分配",
            TaskStatus.Queued => "等待执行资源",
            TaskStatus.Running => "正在执行任务",
            TaskStatus.WaitingInput => "等待补充输入",
            TaskStatus.Verifying => "正在验证成果",
            TaskStatus.Ready => "待交付",
            TaskStatus.Delivering => "正在交付",
            TaskStatus.Completed => "已完成",
            TaskStatus.Failed => "执行失败",
            TaskStatus.Cancelled => "已取消",
            _ => task.Status.ToString()
        };
    }

    public static string? SummarizeEvent(TaskEventRecord? row)
    {
        if (row is null) return null;
        try
        {
            var payload = JsonData.Read<JsonElement>(row.PayloadJson);
            return row.Type switch
            {
                "task.submitted" => "任务已发布，等待分配",
                "task.dispatch_blocked" => payload.TryGetProperty("reason", out var r) ? r.GetString() : "缺少分配配置",
                "task.assigned" => payload.TryGetProperty("agentName", out var a) ? $"已分配给 {a.GetString()}" : "已分配执行 Agent",
                "task.waiting_input" => payload.TryGetProperty("question", out var q) ? q.GetString() : "等待补充输入",
                "task.execution_reported" => payload.TryGetProperty("summary", out var s) ? s.GetString() : "已提交候选成果",
                "artifact.collected" => payload.TryGetProperty("fileCount", out var fc) ? $"已收集 {fc.GetInt32()} 个变更文件" : "已收集代码变更成果",
                "task.validated" => payload.TryGetProperty("summary", out var vs) ? vs.GetString() : "已完成验证检查",
                "task.validation_rework" => payload.TryGetProperty("attempt", out var a) ? $"验证未通过，触发第 {a.GetInt32()} 次自动返工" : "验证未通过，等待返工",
                "task.delivered" => payload.TryGetProperty("revision", out var rev) && rev.GetString() is { } rv
                    ? $"已交付（版本 {(rv.Length > 12 ? rv[..8] : rv)}）"
                    : "已完成仓库交付",
                "task.delivery_uncertain" => payload.TryGetProperty("message", out var um) ? um.GetString() : "交付结果待核实",
                "task.delivery_failed" => payload.TryGetProperty("message", out var fm) ? fm.GetString() : "仓库交付失败",
                "task.interrupted" => payload.TryGetProperty("message", out var im) ? im.GetString() : "执行过程异常中断，已完成退出核查",
                "task.cancelled" => "任务已取消",
                "task.failed" => payload.TryGetProperty("message", out var m) ? m.GetString() : "执行失败",
                "workspace.preparing" => "正在准备独立工作区",
                "workspace.checked_out" => "代码检出完成",
                "workspace.ready" => "工作区初始化完成",
                "workspace.restored_from_artifact" => "已从成果存储重建工作区",
                "workspace.cleaned" => "已回收过期工作区",
                "workspace.cleanup_skipped" => payload.TryGetProperty("reason", out var cr) ? cr.GetString() : "保留工作区（跳过清理）",
                "runner.reconciled_running" => "服务重启后已核对并继续当前运行",
                "runner.crashed_reconciled" => "已完成异常中断运行与子进程核查",
                "agent.message" => payload.TryGetProperty("text", out var t) ? Truncate(t.GetString(), 120) : null,
                "agent.tool_call" => payload.TryGetProperty("title", out var t) ? $"调用工具：{t.GetString()}" : "执行工具操作",
                "work.queued" => payload.TryGetProperty("kind", out var k) ? $"已入队（{k.GetString()}）" : "阶段工作已入队",
                "work.claimed" => "Runner 已领取工作",
                "work.completed" => "阶段工作已完成",
                _ => row.Type
            };
        }
        catch { return row.Type; }
    }

    public static async Task<TaskCardDto[]> BuildCardsAsync(OrchestrationDbContext db, IReadOnlyCollection<TaskRecord> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var taskIds = rows.Select(x => x.Id).ToArray();
        var projectIds = rows.Select(x => x.ProjectId).Distinct().ToArray();
        var agentIds = rows.Where(x => x.SelectedAgentProfileId.HasValue).Select(x => x.SelectedAgentProfileId!.Value).Distinct().ToArray();
        var projects = await db.Projects.AsNoTracking().Where(x => projectIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => (x.Name, x.RepositoryType), ct);
        var agents = agentIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.AgentProfiles.AsNoTracking().Where(x => agentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var latestIds = await db.Events.AsNoTracking()
            .Where(e => e.TaskId != null && taskIds.Contains(e.TaskId.Value) && !e.IsReplay && e.Type != "work.queued" && e.Type != "work.completed")
            .GroupBy(e => e.TaskId!.Value)
            .Select(g => g.Max(e => e.EventId))
            .ToListAsync(ct);
        var latestEvents = latestIds.Count == 0
            ? new Dictionary<Guid, TaskEventRecord>()
            : await db.Events.AsNoTracking().Where(e => latestIds.Contains(e.EventId)).ToDictionaryAsync(e => e.TaskId!.Value, ct);
        return rows.Select(row =>
        {
            var project = projects.GetValueOrDefault(row.ProjectId, ("未知项目", RepositoryType.Git));
            var agentName = row.SelectedAgentProfileId is { } aid ? agents.GetValueOrDefault(aid) : null;
            var latest = latestEvents.GetValueOrDefault(row.Id);
            return new TaskCardDto(row.Id, row.DisplayNumber, row.Title, row.ProjectId, project.Item1, project.Item2,
                JsonData.Read<BranchReference>(row.SourceBranchJson), row.Status, DisplayStage(row),
                agentName, SummarizeEvent(latest) ?? row.WaitingReason, row.WaitingReason, row.CancellationRequested,
                row.DeliveryStatus, row.UpdatedAtUtc, row.Version);
        }).ToArray();
    }

    private static string? Truncate(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null
        : value.Trim().Length <= max ? value.Trim() : value.Trim()[..max] + "…";
}
