using System.Text.Json;

namespace TaskOrchestration.Core.Contracts;

public sealed record CommandSpec(string Executable, string[] Arguments, string? WorkingDirectory, Dictionary<string, string> Environment, int TimeoutSeconds);
public sealed record SvnBranchMapping(string Name, string Path);
public sealed record SvnBranchLayout(string? TrunkPath, string? BranchesPath, SvnBranchMapping[] ExplicitBranches);
public sealed record BranchReference(RepositoryType RepositoryType, string Key, string DisplayName, string Location);
public sealed record DeliverySettings(DeliveryMode Mode, string? Target, string CommitMessageTemplate);
public sealed record ProjectDto(Guid Id, string Name, string Description, RepositoryType RepositoryType, string RepositoryUrl,
    string DefaultBranch, SvnBranchLayout? SvnBranchLayout, CommandSpec[] SetupCommands, CommandSpec[] ValidationCommands,
    string Instructions, Guid[] CandidateAgentProfileIds, DeliverySettings DeliverySettings, int Version);
public sealed record AgentTimeouts(int? StartupSeconds, int? RunMinutes, int? CancellationGraceSeconds);
public sealed record AgentProfileDto(Guid Id, string Name, AgentRole Role, string Executable, string[] Arguments,
    Dictionary<string, string> Environment, string CapabilityDescription, string[] CapabilityTags, string Instructions,
    JsonElement? SessionOptions, int MaxConcurrency, AgentTimeouts Timeouts, PermissionPolicy PermissionPolicy, bool Enabled, int Version);
public sealed record AgentCapabilitySnapshot(int ProtocolVersion, string? Name, string? Version, bool LoadSession,
    JsonElement AgentCapabilities, JsonElement ClientCapabilities, DateTimeOffset NegotiatedAtUtc);
public sealed record AgentProbeDto(Guid AgentProfileId, int ConfigurationVersion, string RunnerId, DateTimeOffset ProbedAtUtc,
    bool Succeeded, AgentCapabilitySnapshot? Capabilities, ApiError? Error);
public sealed record AgentProbeOperationDto(int ConfigurationVersion, OperationDto Operation);
public sealed record BranchListDto(Guid ProjectId, int ProjectVersion, BranchReference[] Branches, DateTimeOffset? RefreshedAtUtc, Guid? OperationId);
public sealed record StorageUsageDto(string DatabasePath, string WorkspacePath, string ArtifactPath,
    string? DatabaseBytes, string? WorkspaceBytes, string? ArtifactBytes, DateTimeOffset? SampledAtUtc);
public sealed record ToolDiagnosticDto(string Name, bool Available, string Detail);
public sealed record RuntimeStatusDto(bool RunnerOnline, string? RunnerId, DateTimeOffset? LastHeartbeatAtUtc,
    int ActiveWorkCount, int QueuedWorkCount, Guid[] ActiveTaskIds, StorageUsageDto Storage,
    ToolDiagnosticDto[]? Tools = null);
public sealed record RuntimeSettingsDto
{
    public int MaxConcurrentRuns { get; init; } = 4;
    public int DispatcherReservedSlots { get; init; } = 1;
    public int TransientRetryLimit { get; init; } = 3;
    public int AgentStartupTimeoutSeconds { get; init; } = 60;
    public int RunTimeoutMinutes { get; init; } = 60;
    public int CancellationGraceSeconds { get; init; } = 30;
    public int CompletedWorkspaceRetentionDays { get; init; } = 7;
    public int FailedWorkspaceRetentionDays { get; init; } = 14;
    public bool AutoCleanupWorkspaces { get; init; } = true;
    public Guid? DispatcherAgentProfileId { get; init; }
    public int Version { get; init; } = 1;

    public string[] Validate()
    {
        var errors = new List<string>();
        if (MaxConcurrentRuns < 1) errors.Add("MaxConcurrentRuns must be positive.");
        if (DispatcherReservedSlots < 0 || DispatcherReservedSlots >= MaxConcurrentRuns) errors.Add("DispatcherReservedSlots must be within [0, MaxConcurrentRuns).");
        if (TransientRetryLimit < 0) errors.Add("TransientRetryLimit cannot be negative.");
        if (AgentStartupTimeoutSeconds < 1 || RunTimeoutMinutes < 1 || CancellationGraceSeconds < 1) errors.Add("Timeouts must be positive.");
        if (CompletedWorkspaceRetentionDays < 1 || FailedWorkspaceRetentionDays < 1) errors.Add("Retention days must be positive.");
        return [.. errors];
    }
}
