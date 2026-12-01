namespace TaskOrchestration.Core.Contracts;

public sealed record StartOperationRequest(Guid OperationId, int ExpectedVersion);
public sealed record AgentProbeWork(AgentProfileDto Agent);
public sealed record BranchQueryWork(ProjectDto Project);
public sealed record DispatchWork(TaskDto Task, ProjectDto Project, AgentProfileDto DispatcherAgent, AgentProfileDto[] CandidateWorkers,
    TaskInputDto[] Inputs, AttachmentDto[] Attachments);
public sealed record DispatchResult(Guid? SelectedAgentProfileId, string? Reason, string? Question, string? SessionId, string? RawOutput);
public sealed record ExecuteWork(TaskDto Task, ProjectDto Project, AgentProfileDto WorkerAgent, TaskInputDto[] PendingInputs,
    AttachmentDto[] Attachments, string? PreviousSessionId, Guid? ExistingWorkspaceId, int? ExistingGeneration,
    string? ExistingBaseRevision, long PreviousActiveElapsedMilliseconds, string? HandoffSummary,
    Guid? RestoreFromArtifactId = null, string[]? UncertainInputNotes = null, TaskInputDto[]? UncertainInputs = null);
public sealed record ExecutionReportDto(string Outcome, string Summary, string[] Artifacts, string[] Validation, string[] Blockers, string? Question);
public sealed record ExecuteResult(ExecuteOutcome Outcome, string? Summary, string? Question, string? SessionId,
    Guid? WorkspaceId, int? WorkspaceGeneration, string? BaseRevision, long ActiveElapsedMilliseconds,
    ExecutionReportDto? Report, Guid? ArtifactId = null, int? RequirementVersion = null);
public sealed record ValidateWork(Guid TaskId, ProjectDto Project, BranchReference Branch, int RequirementVersion,
    Guid? ArtifactId, int WorkspaceGeneration, string BaseRevision, int ReworkAttempt);
public sealed record ValidateResult(Guid? ArtifactId, int RequirementVersion, bool Configured, bool Passed,
    ValidationCommandResultDto[] Commands, string[] UnverifiedReasons, string Summary, Guid? ValidationArtifactId = null);
public sealed record DeliverWork(TaskDto Task, ProjectDto Project, Guid ArtifactId, int RequirementVersion,
    string DeliveryKey, string Target, int WorkspaceGeneration, string BaseRevision, bool InspectOnly, string? CompletionSummary);
public sealed record DeliverResult(DeliveryOutcome Outcome, string Target, string? Revision, string? Branch,
    string? CommitMessage, string? ErrorCode, string? ErrorMessage, Guid? DeliveryArtifactId = null);
public sealed record ReserveWorkspaceRequest(LeaseReference Lease, Guid TaskId, Guid RunId, int Generation, ProjectDto Project,
    BranchReference Branch, string BaseRevision, string Context);
public sealed record WorkspaceReservationDto(Guid WorkspaceId, int Generation, string Path, string State);
public sealed record WorkspaceDependencyDto(string Path, string Location, string Revision);
public sealed record WorkspaceCheckoutDto(BranchReference Branch, string Revision, string? TaskBranch, WorkspaceDependencyDto[] Dependencies);
public sealed record ReportWorkspacePreparedRequest(LeaseReference Lease, Guid TaskId, Guid? OwningRunId, int Generation,
    int ProjectVersion, string BaseRevision, BranchReference Branch, string State, WorkspaceCheckoutDto Checkout, DateTimeOffset UpdatedAtUtc);
public sealed record ReleaseWorkspaceRequest(LeaseReference Lease, Guid RunId, bool ProcessExitConfirmed);
public sealed record UpdateRunStateRequest(LeaseReference Lease, string? SessionId, RunStatus? Status,
    long? ActiveElapsedMilliseconds, Guid? WorkspaceId, string? BaseRevision);
public sealed record CompletionResponse(Guid WorkItemId, WorkItemStatus Status);
public sealed record RunnerManifestReportDto(LeaseReference Lease, RunStatus Status, Guid? TaskId, Guid? RunId,
    int WorkspaceGeneration, bool ProcessExitConfirmed, bool ProcessAlive, DateTimeOffset UpdatedAtUtc);
public sealed record ReconcileRunnerRequest(string RunnerId, RunnerManifestReportDto[] Manifests);
public sealed record ReconcileDecisionDto(Guid WorkItemId, bool KeepRunning, bool CancelWork, DateTimeOffset? LeaseExpiresAtUtc, string? Reason);
public sealed record ReconcileRunnerResponse(ReconcileDecisionDto[] Decisions);
public sealed record CleanupSummaryDto(int CleanedWorkspaces, int SkippedWorkspaces, int CleanedAttachments);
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
