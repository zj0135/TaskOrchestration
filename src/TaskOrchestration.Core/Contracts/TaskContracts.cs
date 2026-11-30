using System.Text.Json;

namespace TaskOrchestration.Core.Contracts;

public static class TaskLimits
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 10000;
    public const int AcceptanceCriteriaMaxLength = 10000;
    public const int InputMaxLength = 10000;
    public const long AttachmentMaxBytes = 20L * 1024 * 1024;
}

public sealed record TaskValidationLimitsDto(int TitleMaxLength, int DescriptionMaxLength, int AcceptanceCriteriaMaxLength, int InputMaxLength, string AttachmentMaxBytes);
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
public sealed record FileChangeDto(Guid Id, string Path, string? PreviousPath, ChangeKind Kind, bool IsBinary, bool HasPropertyChanges,
    int AddedLines, int DeletedLines, string BeforeSizeBytes, string AfterSizeBytes, bool Truncated);
public sealed record FileDiffDto(Guid ArtifactId, Guid FileId, string Path, string? PreviousPath, ChangeKind Kind, bool IsBinary,
    bool HasPropertyChanges, string? BeforeText, string? AfterText, string? UnifiedDiff, bool Truncated, string BeforeSizeBytes,
    string AfterSizeBytes, Dictionary<string, string> BeforeProperties, Dictionary<string, string> AfterProperties);
public sealed record BoardColumnDto(BoardColumn Column, int TotalCount, TaskCardDto[] Items, string? NextCursor);
public sealed record TaskBoardDto(BoardColumnDto[] Columns, int FailedCount, int CancelledCount);
public sealed record TaskCardDto(Guid Id, string DisplayNumber, string Title, Guid ProjectId, string ProjectName,
    RepositoryType RepositoryType, BranchReference SourceBranch, TaskStatus Status, string DisplayStage,
    string? SelectedAgentName, string? LatestProgress, string? WaitingReason, bool CancelRequested,
    DeliveryStatus DeliveryStatus, DateTimeOffset UpdatedAtUtc, int Version);
public sealed record DeliveryRecordDto(Guid ArtifactId, string Target, DeliveryMode Mode, DeliveryStatus Status,
    string? Revision, string? Branch, string? CommitMessage, string? ErrorMessage, DateTimeOffset? DeliveredAtUtc);
public sealed record TaskDetailDto(TaskDto Task, string ProjectName, RepositoryType RepositoryType, string? SelectedAgentName,
    string DisplayStage, AttachmentDto[] Attachments, TaskInputDto[] Inputs, string? EventCursor, Guid? CurrentArtifactId,
    string? ValidationSummary, DeliveryRecordDto? Delivery);
public sealed record TaskChangesDto(Guid TaskId, Guid? ArtifactId, int RequirementVersion, string? BaseRevision,
    FileChangeDto[] Changes, int AddedLines, int DeletedLines, string? Summary);
public sealed record ValidationCommandResultDto(string Executable, string[] Arguments, string? WorkingDirectory,
    int ExitCode, long DurationMilliseconds, string Output, bool Truncated);
public sealed record TaskValidationDto(Guid TaskId, Guid? ArtifactId, int RequirementVersion, bool Configured, bool Passed,
    string Status, ValidationCommandResultDto[] Commands, string[] UnverifiedReasons, string? Message);
public sealed record HealthResponse(string Status, string Service, string Version, DateTimeOffset TimestampUtc);
