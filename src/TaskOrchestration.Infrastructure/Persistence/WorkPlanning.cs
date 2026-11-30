using System.Text.Json;
using TaskOrchestration.Core.Contracts;
using TaskStatus = TaskOrchestration.Core.Contracts.TaskStatus;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed record WorkPlan(WorkItemKind Kind, string IdempotencyKey, JsonElement Payload, Guid? TaskId = null,
    Guid? AgentProfileId = null, Guid? ProjectId = null, Guid? RunId = null, DateTimeOffset? AvailableAtUtc = null);
public sealed record WorkTransition(TaskStatus? TaskStatus, WorkPlan[] NextWork);

// Stage policies run inside a short DB transaction and must never perform external I/O.
public interface IWorkCompletionPolicy
{
    WorkTransition Plan(WorkItemDto work, CompleteWorkRequest completion);
}
public sealed class DiagnosticCompletionPolicy : IWorkCompletionPolicy
{
    public WorkTransition Plan(WorkItemDto work, CompleteWorkRequest completion)
    {
        if (work.Kind is not (WorkItemKind.ProbeAgent or WorkItemKind.QueryBranches))
            throw new DomainException("work_kind_not_implemented", "This stage has no completion policy yet.", 409);
        return new(null, []);
    }
}
