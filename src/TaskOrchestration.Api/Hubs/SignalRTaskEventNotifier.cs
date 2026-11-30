using Microsoft.AspNetCore.SignalR;
using TaskOrchestration.Api.Hubs;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.Hubs;

public sealed class SignalRTaskEventNotifier(IHubContext<TaskHub> hub) : ITaskEventNotifier
{
    public async Task PublishAsync(TaskNotificationBatch batch, CancellationToken ct = default)
    {
        if (batch.UpdatedTasks.Length > 0)
        {
            await hub.Clients.Group(TaskHub.BoardGroup).SendAsync("BoardUpdated", batch.UpdatedTasks, ct);
            foreach (var card in batch.UpdatedTasks)
                await hub.Clients.Group(TaskHub.TaskGroup(card.Id)).SendAsync("TaskUpdated", card, ct);
        }

        foreach (var group in batch.Events.GroupBy(x => x.TaskId))
        {
            if (group.Key == Guid.Empty) continue;
            await hub.Clients.Group(TaskHub.TaskGroup(group.Key)).SendAsync("TaskEventsAdded", group.ToArray(), ct);
        }
    }
}
