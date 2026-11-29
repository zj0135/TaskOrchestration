using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AgentClientProtocol;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Processes;

namespace TaskOrchestration.Infrastructure.Acp;

public sealed class AcpAgentClient : IAgentClient
{
    private sealed class Session(string cwd)
    {
        public string Cwd { get; } = cwd;
        public SemaphoreSlim Gate { get; } = new(1);
        public volatile bool Replay;
        public volatile bool Cancelling;
        public Task<JsonElement>? ActivePrompt;
    }

    private readonly IManagedProcess process;
    private readonly JsonRpcConnection connection;
    private readonly BoundedText stderr = new(64 * 1024);
    private readonly Task stderrDrain;
    private readonly ConcurrentDictionary<string, Session> sessions = new();
    private readonly Channel<AgentSessionEvent> events = Channel.CreateBounded<AgentSessionEvent>(new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.Wait });
    private readonly PermissionPolicy permissionPolicy;
    private readonly TimeSpan requestTimeout;
    private readonly TimeSpan cancellationGrace;
    private readonly SemaphoreSlim initializeGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    public ChannelReader<AgentSessionEvent> SessionEvents => events.Reader;
    public AgentCapabilitySnapshot? Capabilities { get; private set; }
    public ProcessIdentity ProcessIdentity => process.Identity;
    public string StandardError => stderr.ToString();

    public AcpAgentClient(IProcessHost host, ProcessSpec spec, PermissionPolicy permissionPolicy = PermissionPolicy.AllowOnce,
        TimeSpan? requestTimeout = null, TimeSpan? cancellationGrace = null)
    {
        this.permissionPolicy = permissionPolicy;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(60);
        this.cancellationGrace = cancellationGrace ?? TimeSpan.FromSeconds(30);
        process = host.Start(spec);
        stderrDrain = stderr.DrainAsync(process.Error);
        connection = new(process.Output, process.Input, HandleRequestAsync, HandleNotification);
    }

    public async Task<AgentCapabilitySnapshot> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await initializeGate.WaitAsync(cancellationToken);
        try
        {
            if (Capabilities is not null) return Capabilities;
            var capabilities = new ClientCapabilities { Fs = new FileSystemCapability { ReadTextFile = true, WriteTextFile = true }, Terminal = false };
            var request = new InitializeRequest { ProtocolVersion = 1, ClientCapabilities = capabilities, ClientInfo = new Implementation { Name = "task-orchestration", Version = "0.1.0" } };
            var raw = await RequestAsync("initialize", request, cancellationToken);
            var response = raw.Deserialize<InitializeResponse>() ?? throw new AcpProtocolException("Missing initialize result.");
            if (response.ProtocolVersion != 1) throw new AcpProtocolException($"Unsupported ACP protocol version {response.ProtocolVersion}; v1 is required.");
            Capabilities = new(1, response.AgentInfo?.Name, response.AgentInfo?.Version, response.AgentCapabilities.LoadSession,
                raw.GetProperty("agentCapabilities").Clone(), JsonSerializer.SerializeToElement(capabilities), DateTimeOffset.UtcNow);
            return Capabilities;
        }
        finally { initializeGate.Release(); }
    }

    public async Task<string> CreateSessionAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        var cwd = ValidateWorkingDirectory(workingDirectory);
        var result = await RequestAsync("session/new", new NewSessionRequest { Cwd = cwd, McpServers = [] }, cancellationToken);
        var id = result.GetProperty("sessionId").GetString() ?? throw new AcpProtocolException("Missing sessionId.");
        if (!sessions.TryAdd(id, new(cwd))) throw new AcpProtocolException("Agent returned a duplicate sessionId.");
        return id;
    }

    public async Task LoadSessionAsync(string sessionId, string workingDirectory, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        if (!Capabilities!.LoadSession) throw new NotSupportedException("Agent did not advertise loadSession. Create a new session and provide handoff material.");
        var cwd = ValidateWorkingDirectory(workingDirectory);
        var session = sessions.GetOrAdd(sessionId, _ => new(cwd));
        if (!string.Equals(cwd, session.Cwd, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cannot move an existing session to another workspace.");
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            session.Replay = true;
            await RequestAsync("session/load", new LoadSessionRequest { SessionId = sessionId, Cwd = cwd, McpServers = [] }, cancellationToken);
        }
        finally { session.Replay = false; session.Gate.Release(); }
    }

    public async Task<AgentTurnResult> PromptAsync(string sessionId, string text, CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            session.Cancelling = false;
            var request = new PromptRequest { SessionId = sessionId, Prompt = [new TextContentBlock { Text = text }] };
            var prompt = connection.RequestAsync("session/prompt", request, lifetime.Token);
            session.ActivePrompt = prompt;
            JsonElement result;
            try { result = await prompt.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await CancelAsync(sessionId, CancellationToken.None);
                throw;
            }
            return new(result.GetProperty("stopReason").GetString() ?? throw new AcpProtocolException("Missing stopReason."));
        }
        finally { session.ActivePrompt = null; session.Gate.Release(); }
    }

    public async Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = GetSession(sessionId);
        var prompt = session.ActivePrompt;
        if (prompt is null || prompt.IsCompleted) return;
        session.Cancelling = true;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(cancellationGrace);
            await connection.NotifyAsync("session/cancel", new CancelNotification { SessionId = sessionId }, deadline.Token);
            await prompt.WaitAsync(deadline.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or AcpRemoteException)
        {
            await process.StopAsync();
            try { await prompt; } catch (Exception stopped) when (stopped is IOException or OperationCanceledException or AcpRemoteException) { }
        }
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        deadline.CancelAfter(requestTimeout);
        try { return await connection.RequestAsync(method, parameters, deadline.Token); }
        catch (OperationCanceledException)
        {
            // Setup may have completed remotely; do not reuse this ambiguous connection.
            await process.StopAsync();
            throw;
        }
    }

    private void HandleNotification(string method, JsonElement parameters)
    {
        if (method != "session/update") return;
        var id = parameters.GetProperty("sessionId").GetString()!;
        var update = parameters.GetProperty("update");
        var kind = update.GetProperty("sessionUpdate").GetString()!;
        var replay = sessions.TryGetValue(id, out var session) && session.Replay;
        if (!events.Writer.TryWrite(new(id, kind, update.Clone(), replay, DateTimeOffset.UtcNow)))
            throw new AcpProtocolException("Session event buffer is full; consumer must drain events continuously.");
    }

    private async Task<JsonElement> HandleRequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (method is not ("fs/read_text_file" or "fs/write_text_file" or "session/request_permission"))
            throw new AcpRemoteException(-32601, $"Client capability is not implemented: {method}");
        var session = GetSession(parameters.GetProperty("sessionId").GetString()!);
        if (method == "session/request_permission")
        {
            var options = parameters.GetProperty("options").EnumerateArray();
            var kind = permissionPolicy == PermissionPolicy.AllowOnce && !session.Cancelling ? "allow_once" : "reject_once";
            var option = options.FirstOrDefault(x => x.GetProperty("kind").GetString() == kind);
            return session.Cancelling || option.ValueKind == JsonValueKind.Undefined
                ? JsonSerializer.SerializeToElement(new { outcome = new { outcome = "cancelled" } })
                : JsonSerializer.SerializeToElement(new { outcome = new { outcome = "selected", optionId = option.GetProperty("optionId").GetString() } });
        }
        if (session.Cancelling) throw new AcpRemoteException(-32800, "Session is cancelling.");
        var path = WorkspaceFiles.Resolve(session.Cwd, parameters.GetProperty("path").GetString()!);
        if (method == "fs/write_text_file")
        {
            var content = parameters.GetProperty("content").GetString()!;
            if (content.Length > 1024 * 1024) throw new AcpRemoteException(-32602, "Text file exceeds 1 MiB character limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, new System.Text.UTF8Encoding(false), cancellationToken);
            return JsonSerializer.SerializeToElement(new { });
        }
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new AcpRemoteException(-32602, "Text file exceeds 4 MiB limit.");
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (parameters.TryGetProperty("line", out var line) || parameters.TryGetProperty("limit", out _))
        {
            var start = line.ValueKind == JsonValueKind.Number ? line.GetInt32() : 1;
            var limit = parameters.TryGetProperty("limit", out var l) ? l.GetInt32() : int.MaxValue;
            if (start < 1 || limit < 0) throw new AcpRemoteException(-32602, "Invalid line range.");
            text = string.Join('\n', text.Split('\n').Skip(start - 1).Take(limit));
        }
        return JsonSerializer.SerializeToElement(new { content = text });
    }

    private void EnsureInitialized() { if (Capabilities is null) throw new InvalidOperationException("Initialize ACP before creating sessions."); }
    private Session GetSession(string id) => sessions.TryGetValue(id, out var session) ? session : throw new AcpRemoteException(-32602, "Unknown session.");
    private static string ValidateWorkingDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) throw new ArgumentException("Session cwd must be an existing absolute directory.", nameof(path));
        return Path.GetFullPath(path);
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await process.StopAsync(); }
        finally
        {
            await connection.DisposeAsync();
            await stderrDrain;
            events.Writer.TryComplete();
            await process.DisposeAsync();
            lifetime.Dispose();
        }
    }
}
