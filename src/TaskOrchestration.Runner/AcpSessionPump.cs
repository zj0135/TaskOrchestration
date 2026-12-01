using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Runner;

internal sealed class AcpSessionPump
{
    private readonly ClaimedWorkDto work;
    private readonly RunnerState state;
    private readonly StringBuilder turnBuffer = new();
    private readonly StringBuilder pendingChunk = new();
    private readonly object gate = new();
    private bool pendingReplay;
    private DateTimeOffset lastFlush = DateTimeOffset.UtcNow;
    private int activeHandlers;
    private TaskCompletionSource? idleWaiter;

    public AcpSessionPump(ClaimedWorkDto work, RunnerState state)
    {
        this.work = work;
        this.state = state;
    }

    public void ResetTurn()
    {
        lock (gate) turnBuffer.Clear();
    }

    public string CurrentTurnText()
    {
        lock (gate) return turnBuffer.ToString();
    }

    public async Task DrainAsync(IAgentClient client, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var reader = client.SessionEvents;
        var flushTask = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                    await FlushChunkAsync(force: false);
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            while (await reader.WaitToReadAsync(ct))
            {
                lock (gate) activeHandlers++;
                try
                {
                    if (reader.TryRead(out var item))
                        await HandleEventAsync(item);
                }
                finally
                {
                    TaskCompletionSource? toNotify = null;
                    lock (gate)
                    {
                        activeHandlers--;
                        if (activeHandlers == 0 && reader.Count == 0)
                        {
                            toNotify = idleWaiter;
                            idleWaiter = null;
                        }
                    }
                    toNotify?.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            timer.Dispose();
            try { await flushTask; } catch { }
            await FlushChunkAsync(force: true);
            lock (gate)
            {
                idleWaiter?.TrySetResult();
                idleWaiter = null;
            }
        }
    }

    public async Task FlushTurnMessagesAsync(IAgentClient client)
    {
        Task? wait = null;
        lock (gate)
        {
            if (activeHandlers > 0 || client.SessionEvents.Count > 0)
            {
                idleWaiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = idleWaiter.Task;
            }
        }
        if (wait is not null) await wait.WaitAsync(TimeSpan.FromSeconds(5));
        await FlushChunkAsync(force: true);
    }

    private async Task HandleEventAsync(AgentSessionEvent item)
    {
        switch (item.Kind)
        {
            case "agent_message_chunk":
            {
                var text = ExtractText(item.Payload);
                if (string.IsNullOrEmpty(text)) return;
                var shouldFlush = false;
                lock (gate)
                {
                    if (!item.IsReplay) turnBuffer.Append(text);
                    if (pendingChunk.Length > 0 && pendingReplay != item.IsReplay)
                        shouldFlush = true;
                    pendingChunk.Append(text);
                    pendingReplay = item.IsReplay;
                    if (pendingChunk.Length >= 2048 || (DateTimeOffset.UtcNow - lastFlush).TotalMilliseconds >= 250)
                        shouldFlush = true;
                }
                if (shouldFlush) await FlushChunkAsync(force: true);
                break;
            }
            case "agent_thought_chunk":
                // Do not expose raw internal reasoning chunks as normal timeline messages.
                break;
            case "tool_call":
            case "tool_call_update":
            {
                await FlushChunkAsync(force: true);
                var payload = new
                {
                    toolCallId = TryString(item.Payload, "toolCallId"),
                    title = TryString(item.Payload, "title") ?? item.Kind,
                    kind = TryString(item.Payload, "kind"),
                    status = TryString(item.Payload, "status"),
                    raw = item.Payload
                };
                await AppendAsync("agent.tool_call", payload, item.IsReplay);
                break;
            }
            case "plan":
                await FlushChunkAsync(force: true);
                await AppendAsync("agent.plan", item.Payload, item.IsReplay);
                break;
        }
    }

    private async Task FlushChunkAsync(bool force)
    {
        string? text = null;
        var replay = false;
        lock (gate)
        {
            if (pendingChunk.Length == 0) return;
            if (!force && (DateTimeOffset.UtcNow - lastFlush).TotalMilliseconds < 250 && pendingChunk.Length < 2048) return;
            text = pendingChunk.ToString();
            replay = pendingReplay;
            pendingChunk.Clear();
            lastFlush = DateTimeOffset.UtcNow;
        }
        if (!string.IsNullOrEmpty(text))
            await AppendAsync("agent.message", new { text }, replay);
    }

    public Task AppendAsync(string type, object payload, bool isReplay = false) =>
        state.AppendEventAsync(new(Guid.NewGuid(), work.Lease, work.Work.TaskId, work.Work.RunId, type,
            FitPayload(JsonSerializer.SerializeToElement(payload, ContractJson.Create())), isReplay, DateTimeOffset.UtcNow));

    // The API rejects events whose payload exceeds 65536 characters (WorkQueue.ReportEventsAsync).
    // Tool call payloads can embed whole file contents/diffs, so keep a margin and degrade to a
    // compact summary instead of letting the event poison the whole spool queue.
    internal const int MaxPayloadChars = 60000;
    private const int TruncatedTextChars = 4000;

    private static JsonElement FitPayload(JsonElement payload)
    {
        if (payload.GetRawText().Length <= MaxPayloadChars) return payload;

        var options = ContractJson.Create();
        var truncated = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? text = null;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in payload.EnumerateObject())
            {
                // Keep small scalar fields (toolCallId/title/kind/status...) so the timeline stays useful.
                var raw = property.Value.GetRawText();
                if (raw.Length <= 1024) truncated[property.Name] = property.Value.Clone();
                else if (text is null && property.Value.ValueKind == JsonValueKind.String)
                    text = property.Value.GetString();
            }
        }

        if (text is not null)
            truncated["text"] = JsonSerializer.SerializeToElement(
                text.Length <= TruncatedTextChars ? text : text[..TruncatedTextChars] + "…[truncated]", options);
        truncated["payloadTruncated"] = JsonSerializer.SerializeToElement(true, options);
        truncated["payloadOriginalChars"] = JsonSerializer.SerializeToElement(payload.GetRawText().Length, options);

        var fitted = JsonSerializer.SerializeToElement(truncated, options);
        if (fitted.GetRawText().Length <= MaxPayloadChars) return fitted;

        // Last resort: drop everything but the marker so the event can never block the queue.
        return JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["payloadTruncated"] = JsonSerializer.SerializeToElement(true, options),
            ["payloadOriginalChars"] = JsonSerializer.SerializeToElement(payload.GetRawText().Length, options)
        }, options);
    }

    public static string? ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var fenced = Regex.Matches(text, "```(?:json)?\\s*([\\s\\S]*?)```", RegexOptions.IgnoreCase);
        for (var i = fenced.Count - 1; i >= 0; i--)
        {
            var candidate = fenced[i].Groups[1].Value.Trim();
            if (IsValidJsonObject(candidate)) return candidate;
        }
        for (var end = text.LastIndexOf('}'); end >= 0; end = text.LastIndexOf('}', end - 1))
        {
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var i = end; i >= 0; i--)
            {
                var c = text[i];
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && inString) { escaped = true; continue; }
                if (c == '"') { inString = !inString; continue; }
                if (inString) continue;
                if (c == '}') depth++;
                else if (c == '{')
                {
                    depth--;
                    if (depth == 0)
                    {
                        var slice = text[i..(end + 1)];
                        if (IsValidJsonObject(slice)) return slice;
                        break;
                    }
                }
            }
            if (end == 0) break;
        }
        return null;
    }

    private static bool IsValidJsonObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    private static string? ExtractText(JsonElement payload)
    {
        if (payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            return text.GetString();
        return null;
    }

    private static string? TryString(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
