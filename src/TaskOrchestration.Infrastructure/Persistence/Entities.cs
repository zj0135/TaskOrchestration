using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public abstract class VersionedRecord { public int Version { get; set; } = 1; }
public sealed class ProjectRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public RepositoryType RepositoryType { get; set; }
    public string RepositoryUrl { get; set; } = "";
    public string ConfigurationJson { get; set; } = "{}";
    public string? BranchCacheJson { get; set; }
}
public sealed class AgentProfileRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public AgentRole Role { get; set; }
    public bool Enabled { get; set; }
    public int MaxConcurrency { get; set; }
    public string ConfigurationJson { get; set; } = "{}";
    public string? LastProbeJson { get; set; }
}
public sealed class RuntimeSettingsRecord : VersionedRecord
{
    public int Id { get; set; } = 1;
    public string ConfigurationJson { get; set; } = "{}";
}
public sealed class TaskRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public string DisplayNumber { get; set; } = "";
    public Guid ProjectId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string AcceptanceCriteria { get; set; } = "";
    public string SourceBranchJson { get; set; } = "{}";
    public int RequirementVersion { get; set; } = 1;
    public TaskStatus Status { get; set; }
    public string? WaitingReason { get; set; }
    public bool CancellationRequested { get; set; }
    public DeliveryStatus DeliveryStatus { get; set; }
    public Guid? SelectedAgentProfileId { get; set; }
    public Guid? CurrentRunId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
public sealed class TaskInputRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public Guid OperationId { get; set; }
    public TaskInputKind Kind { get; set; }
    public string Content { get; set; } = "";
    public int RequirementVersion { get; set; }
    public InputDeliveryStatus DeliveryStatus { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class RunRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public AgentRole Role { get; set; }
    public int Attempt { get; set; }
    public Guid AgentProfileId { get; set; }
    public string RunnerId { get; set; } = "";
    public string? SessionId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public string? BaseRevision { get; set; }
    public int RequirementVersion { get; set; }
    public string ConfigurationSnapshotJson { get; set; } = "{}";
    public RunStatus Status { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public DateTimeOffset? LastHeartbeatAtUtc { get; set; }
    public long ActiveElapsedMilliseconds { get; set; }
    public Guid? LastAcknowledgedInputId { get; set; }
    public string? ErrorJson { get; set; }
}
public sealed class WorkItemRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? AgentProfileId { get; set; }
    public Guid? ProjectId { get; set; }
    public WorkItemKind Kind { get; set; }
    public WorkItemStatus Status { get; set; }
    public int Generation { get; set; } = 1;
    public string IdempotencyKey { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string? ResultJson { get; set; }
    public string? SettingsSnapshotJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset AvailableAtUtc { get; set; }
    public string? LeaseOwner { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }
    public bool CancellationRequested { get; set; }
    public bool ProcessExitConfirmed { get; set; }
    public int RetryCount { get; set; }
    public string? LastErrorJson { get; set; }
    public Guid? CompletionOperationId { get; set; }
    public string? CompletionHash { get; set; }
    public Guid? RetryOfWorkItemId { get; set; }
}
public sealed class WorkspaceRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public int Generation { get; set; }
    public RepositoryType RepositoryType { get; set; }
    public string Path { get; set; } = "";
    public string RepositoryReferenceJson { get; set; } = "{}";
    public string BaseRevision { get; set; } = "";
    public Guid? OwningRunId { get; set; }
    public string State { get; set; } = "Preparing";
    public WorkspaceCleanupStatus CleanupStatus { get; set; } = WorkspaceCleanupStatus.Active;
    public DateTimeOffset? CleanedAtUtc { get; set; }
    public string? CleanupMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class TaskEventRecord
{
    public long EventId { get; set; }
    public Guid SourceEventId { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? WorkItemId { get; set; }
    public string Type { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public string? SourceHash { get; set; }
    public bool IsReplay { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class ArtifactRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public Guid RunId { get; set; }
    public ArtifactKind Kind { get; set; }
    public int RequirementVersion { get; set; }
    public string Revision { get; set; } = "";
    public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Path { get; set; } = "";
    public long LengthBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class AttachmentRecord : VersionedRecord
{
    public Guid Id { get; set; }
    public Guid? TaskId { get; set; }
    public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Path { get; set; } = "";
    public long LengthBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class RunnerRecord : VersionedRecord
{
    public string Id { get; set; } = "";
    public DateTimeOffset LastHeartbeatAtUtc { get; set; }
    public string ActiveWorkJson { get; set; } = "[]";
}
public sealed class MutationReceipt
{
    public Guid Id { get; set; }
    public string Scope { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string ResponseJson { get; set; } = "{}";
    public DateTimeOffset CreatedAtUtc { get; set; }
}
public sealed class NumberSequence { public string Id { get; set; } = "tasks"; public long NextValue { get; set; } = 1; }
