namespace TaskOrchestration.Core.Contracts;

public sealed record StartOperationRequest(Guid OperationId, int ExpectedVersion);
public sealed record AgentProbeWork(AgentProfileDto Agent);
public sealed record BranchQueryWork(ProjectDto Project);
public sealed record CompletionResponse(Guid WorkItemId, WorkItemStatus Status);
public sealed record RunnerConnectionOptions
{
    public int HeartbeatSeconds { get; init; } = 5;
    public int OnlineTimeoutSeconds { get; init; } = 20;
    public int LeaseSeconds { get; init; } = 60;
    public void Validate()
    {
        if (HeartbeatSeconds < 1 || OnlineTimeoutSeconds <= HeartbeatSeconds || LeaseSeconds <= OnlineTimeoutSeconds)
            throw new ArgumentException("Runner intervals require 0 < HeartbeatSeconds < OnlineTimeoutSeconds < LeaseSeconds.");
    }
}
