using System.Collections.Concurrent;
using System.Text.Json;

namespace TaskOrchestration.Infrastructure.Acp;

public sealed class AcpProtocolException(string message, Exception? inner = null) : IOException(message, inner);
public sealed class AcpRemoteException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Independent reader, serialized writer, and concurrent callbacks; EOF fails all pending requests.</summary>
internal sealed class JsonRpcConnection : IAsyncDisposable
{
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private readonly Func<string, JsonElement, CancellationToken, Task<JsonElement>> onRequest;
    private readonly Action<string, JsonElement> onNotification;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<int, Task> callbacks = new();
    private readonly SemaphoreSlim writeGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task reading;
    private Exception? failure;
    private int nextId, callbackId;

    public JsonRpcConnection(StreamReader reader, StreamWriter writer,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> onRequest, Action<string, JsonElement> onNotification)
    {
        this.reader = reader; this.writer = writer; this.onRequest = onRequest; this.onNotification = onNotification;
        reading = ReadAsync();
    }

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (failure is { } closed) throw new AcpProtocolException("ACP connection is closed.", closed);
        var id = Interlocked.Increment(ref nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try
        {
            if (failure is { } error) throw new AcpProtocolException("ACP connection is closed.", error);
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellationToken);
            return await completion.Task.WaitAsync(cancellationToken);
        }
        finally { pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, object parameters, CancellationToken cancellationToken) =>
        WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellationToken);

    private async Task WriteAsync(object message, CancellationToken cancellationToken)
    {
        await writeGate.WaitAsync(cancellationToken);
        try { await writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), cancellationToken); await writer.FlushAsync(cancellationToken); }
        finally { writeGate.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            // Bound framing before parsing, including a peer that never sends a newline.
            var line = new System.Text.StringBuilder();
            var chars = new char[4096];
            while (true)
            {
                var length = await reader.ReadAsync(chars.AsMemory(), lifetime.Token);
                if (length == 0) throw new AcpProtocolException("ACP stdout closed before the connection was disposed.");
                for (var i = 0; i < length; i++)
                {
                    if (chars[i] != '\n')
                    {
                        line.Append(chars[i]);
                        if (line.Length > 4 * 1024 * 1024) throw new AcpProtocolException("ACP frame exceeded 4 MiB of text.");
                        continue;
                    }
                    if (line.Length == 0) continue;
                    HandleMessage(line.ToString());
                    line.Clear();
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex is AcpProtocolException ? ex : new AcpProtocolException("ACP reader stopped: " + ex.Message, ex);
            foreach (var request in pending.Values) request.TrySetException(failure);
            await lifetime.CancelAsync();
        }
    }

    private void HandleMessage(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
            throw new AcpProtocolException("Invalid JSON-RPC envelope.");
        var hasId = root.TryGetProperty("id", out var id);
        if (hasId && id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw new AcpProtocolException("Invalid JSON-RPC id.");
        if (root.TryGetProperty("method", out var method))
        {
            var name = method.GetString() ?? throw new AcpProtocolException("Missing method.");
            var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : JsonSerializer.SerializeToElement(new { });
            if (hasId)
            {
                var key = Interlocked.Increment(ref callbackId);
                var task = RespondAsync(id.Clone(), name, parameters);
                callbacks[key] = task;
                _ = task.ContinueWith(_ => callbacks.TryRemove(key, out var ignored), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else onNotification(name, parameters);
            return;
        }
        if (!hasId || root.TryGetProperty("result", out _) == root.TryGetProperty("error", out _))
            throw new AcpProtocolException("Expected exactly one JSON-RPC result or error.");
        var requestKey = id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText();
        Exception? remoteError = null;
        if (root.TryGetProperty("error", out var error))
            remoteError = new AcpRemoteException(error.GetProperty("code").GetInt32(), error.GetProperty("message").GetString() ?? "ACP error");
        if (!pending.TryRemove(requestKey, out var completion)) return; // response to an abandoned request
        if (remoteError is not null) completion.TrySetException(remoteError);
        else completion.TrySetResult(root.GetProperty("result").Clone());
    }

    private async Task RespondAsync(JsonElement id, string method, JsonElement parameters)
    {
        try
        {
            object response;
            try
            {
                var result = await onRequest(method, parameters, lifetime.Token);
                response = new { jsonrpc = "2.0", id, result };
            }
            catch (Exception ex)
            {
                var code = ex is AcpRemoteException remote ? remote.Code : -32603;
                response = new { jsonrpc = "2.0", id, error = new { code, message = ex.Message } };
            }
            await WriteAsync(response, lifetime.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { /* Disconnect handled by read loop. */ }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await reading;
        await Task.WhenAll(callbacks.Values);
        lifetime.Dispose();
    }
}
