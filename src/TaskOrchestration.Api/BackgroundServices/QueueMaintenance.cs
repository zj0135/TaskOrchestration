using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.BackgroundServices;

public sealed class QueueMaintenance(WorkQueue queue, RuntimeStatusService status, ILogger<QueueMaintenance> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var sampleAfter = DateTimeOffset.MinValue;
        do
        {
            try
            {
                await queue.ReconcileExpiredAsync(stoppingToken);
                if (DateTimeOffset.UtcNow >= sampleAfter)
                {
                    await Task.Run(() => status.Sample(stoppingToken), stoppingToken);
                    sampleAfter = DateTimeOffset.UtcNow.AddSeconds(30);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Queue maintenance failed; persisted work remains available for the next scan."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
