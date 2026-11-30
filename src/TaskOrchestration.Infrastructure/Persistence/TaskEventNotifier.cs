using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed record TaskNotificationBatch(TaskEventDto[] Events, TaskCardDto[] UpdatedTasks);

public interface ITaskEventNotifier
{
    Task PublishAsync(TaskNotificationBatch batch, CancellationToken ct = default);
}

public sealed class NullTaskEventNotifier : ITaskEventNotifier
{
    public Task PublishAsync(TaskNotificationBatch batch, CancellationToken ct = default) => Task.CompletedTask;
}
