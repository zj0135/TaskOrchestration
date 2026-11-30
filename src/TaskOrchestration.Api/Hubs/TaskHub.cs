using Microsoft.AspNetCore.SignalR;

namespace TaskOrchestration.Api.Hubs;

public sealed class TaskHub : Hub
{
    public const string BoardGroup = "board";
    public static string TaskGroup(Guid taskId) => $"task:{taskId:N}";

    public Task SubscribeBoard() => Groups.AddToGroupAsync(Context.ConnectionId, BoardGroup);
    public Task UnsubscribeBoard() => Groups.RemoveFromGroupAsync(Context.ConnectionId, BoardGroup);

    public Task SubscribeTask(Guid taskId) => Groups.AddToGroupAsync(Context.ConnectionId, TaskGroup(taskId));
    public Task UnsubscribeTask(Guid taskId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, TaskGroup(taskId));
}
