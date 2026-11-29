using System.Text.Json;

namespace TaskOrchestration.Core.Contracts;

public sealed record CreateTaskRequest(Guid OperationId, Guid ProjectId, BranchReference SourceBranch, string Title,
    string Description, string AcceptanceCriteria, Guid[] AttachmentIds);
public sealed record TaskDto(Guid Id, string DisplayNumber, Guid ProjectId, string Title, string Description,
    string AcceptanceCriteria, BranchReference SourceBranch, int RequirementVersion, TaskStatus Status, string? WaitingReason,
    Guid? SelectedAgentProfileId, Guid? CurrentRunId, bool CancellationRequested, DeliveryStatus DeliveryStatus,
    BoardColumn? BoardColumn, TaskAction[] AllowedActions, int Version, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);
public sealed record TaskMutationRequest(Guid OperationId, int ExpectedVersion);
public sealed record DeliverTaskRequest(Guid OperationId, int ExpectedVersion, int RequirementVersion, Guid ArtifactId, bool ConfirmUnverifiedCriteria);
public sealed record ContinueTaskRequest(Guid OperationId, int ExpectedVersion, int RequirementVersion, Guid ArtifactId, string Instructions);
public sealed record TaskInputRequest(Guid OperationId, int ExpectedVersion, TaskInputKind Kind, string Content, Guid[] AttachmentIds);
public sealed record TaskInputDto(Guid Id, Guid TaskId, Guid OperationId, TaskInputKind Kind, string Content,
    int RequirementVersion, InputDeliveryStatus DeliveryStatus, DateTimeOffset CreatedAtUtc);
public sealed record TaskEventDto(string EventId, Guid SourceEventId, Guid TaskId, Guid? RunId, string Type,
    JsonElement Payload, bool IsReplay, DateTimeOffset CreatedAtUtc);
public sealed record RunDto(Guid Id, Guid TaskId, AgentRole Role, int Attempt, Guid AgentProfileId, string RunnerId,
    string? SessionId, Guid? WorkspaceId, string? WorkspacePath, string? BaseRevision, int RequirementVersion,
    JsonElement ConfigurationSnapshot, RunStatus Status, DateTimeOffset? StartedAtUtc, DateTimeOffset? FinishedAtUtc,
    DateTimeOffset? LastHeartbeatAtUtc, double ActiveElapsedMilliseconds, Guid? LastAcknowledgedInputId, ApiError? Error);
public sealed record ArtifactDto(Guid Id, Guid TaskId, Guid RunId, ArtifactKind Kind, int RequirementVersion,
    string Revision, string Name, string ContentType, string LengthBytes, string Sha256, DateTimeOffset CreatedAtUtc);
public sealed record AttachmentDto(Guid Id, Guid? TaskId, string Name, string ContentType, string LengthBytes, string Sha256);
public sealed record FileChangeDto(Guid Id, string Path, string? PreviousPath, ChangeKind Kind, bool IsBinary, bool HasPropertyChanges);
public sealed record BoardColumnDto(BoardColumn Column, int TotalCount, TaskDto[] Items, string? NextCursor);
public sealed record TaskBoardDto(BoardColumnDto[] Columns);
public sealed record TaskCardDto(Guid Id, string DisplayNumber, string Title, Guid ProjectId, string ProjectName,
    RepositoryType RepositoryType, BranchReference SourceBranch, TaskStatus Status, string DisplayStage,
    string? SelectedAgentName, string? LatestProgress, string? WaitingReason, bool CancelRequested,
    DeliveryStatus DeliveryStatus, DateTimeOffset UpdatedAtUtc, int Version);
public sealed record TaskDetailDto(TaskDto Task, string? EventCursor, Guid? CurrentArtifactId, string? ValidationSummary);
public sealed record HealthResponse(string Status, string Service, string Version, DateTimeOffset TimestampUtc);
