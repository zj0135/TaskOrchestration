namespace TaskOrchestration.Core.Contracts;

public enum RepositoryType { Git, Svn }
public enum AgentRole { Dispatcher, Worker }
public enum TaskStatus { Submitted, Dispatching, Queued, Running, WaitingInput, Verifying, Ready, Delivering, Completed, Failed, Cancelled }
public enum RunStatus { Preparing, Running, Waiting, Finished, Failed, Interrupted, Cancelling, Cancelled }
public enum WorkItemStatus { Pending, Leased, Running, Succeeded, Failed, Cancelled, Reconciling }
public enum WorkItemKind { Dispatch, Execute, Validate, Deliver, QueryBranches, ProbeAgent }
public enum BoardColumn { Unassigned, Queued, Running, WaitingInput, Ready, Completed }
public enum DeliveryStatus { None, Pending, InProgress, Uncertain, Succeeded, Failed }
public enum TaskAction { AddInput, Cancel, Retry, Deliver, Continue }
public enum TaskInputKind { Supplement, Answer, Rework, Continue }
public enum InputDeliveryStatus { Pending, Sent, Acknowledged, Uncertain }
public enum ArtifactKind { ChangeSet, Report, Validation, Delivery, Handoff }
public enum PermissionPolicy { AllowOnce, Reject }
public enum DeliveryMode { Manual, Automatic }
public enum ChangeKind { Added, Modified, Deleted, Renamed, Copied, PropertyChanged }
public enum ExecuteOutcome { ReadyForValidation, WaitingInput, Failed }
public enum DeliveryOutcome { Succeeded, Conflict, Uncertain, Failed }
public enum WorkspaceCleanupStatus { Active, PendingCleanup, Cleaned, Skipped }

public static class TaskPresentation
{
    public static BoardColumn? GetColumn(TaskStatus status) => status switch
    {
        TaskStatus.Submitted or TaskStatus.Dispatching => BoardColumn.Unassigned,
        TaskStatus.Queued => BoardColumn.Queued,
        TaskStatus.Running or TaskStatus.Verifying or TaskStatus.Delivering => BoardColumn.Running,
        TaskStatus.WaitingInput => BoardColumn.WaitingInput,
        TaskStatus.Ready => BoardColumn.Ready,
        TaskStatus.Completed => BoardColumn.Completed,
        TaskStatus.Failed or TaskStatus.Cancelled => null,
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static IReadOnlyList<TaskAction> AllowedActions(TaskStatus status, bool cancellationRequested, DeliveryStatus deliveryStatus)
    {
        // Cancellation and uncertain remote writes must be reconciled before another mutation.
        if (cancellationRequested || deliveryStatus == DeliveryStatus.Uncertain)
            return [];
        return status switch
        {
            TaskStatus.Completed => [TaskAction.Continue],
            TaskStatus.Failed or TaskStatus.Cancelled => [TaskAction.AddInput, TaskAction.Retry],
            TaskStatus.Ready => [TaskAction.AddInput, TaskAction.Cancel, TaskAction.Deliver],
            TaskStatus.Delivering => [],
            _ => [TaskAction.AddInput, TaskAction.Cancel]
        };
    }
}
