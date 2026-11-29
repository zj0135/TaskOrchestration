using System.Text.Json;
using System.Threading.Channels;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Core.Abstractions;

public sealed record AgentSessionEvent(string SessionId, string Kind, JsonElement Payload, bool IsReplay, DateTimeOffset ReceivedAtUtc);
public sealed record AgentTurnResult(string StopReason);
public interface IAgentClient : IAsyncDisposable
{
    ChannelReader<AgentSessionEvent> SessionEvents { get; }
    AgentCapabilitySnapshot? Capabilities { get; }
    Task<AgentCapabilitySnapshot> InitializeAsync(CancellationToken cancellationToken = default);
    Task<string> CreateSessionAsync(string workingDirectory, CancellationToken cancellationToken = default);
    Task LoadSessionAsync(string sessionId, string workingDirectory, CancellationToken cancellationToken = default);
    Task<AgentTurnResult> PromptAsync(string sessionId, string text, CancellationToken cancellationToken = default);
    Task CancelAsync(string sessionId, CancellationToken cancellationToken = default);
}
