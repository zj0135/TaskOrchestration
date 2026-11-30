using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.BackgroundServices;

public sealed class QueueMaintenance(WorkQueue queue, RuntimeStatusService status, WorkspaceCleanupService cleanup,
    ILogger<QueueMaintenance> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await queue.StartupReconcileAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogError(ex, "Startup queue reconciliation failed; periodic maintenance will retry."); }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var sampleAfter = DateTimeOffset.MinValue;
        var cleanupAfter = DateTimeOffset.MinValue;
        do
        {
            try
            {
                await queue.ReconcileExpiredAsync(stoppingToken);
                var now = DateTimeOffset.UtcNow;
                if (now >= cleanupAfter)
                {
                    await cleanup.RunAsync(respectAutoSetting: true, ct: stoppingToken);
                    cleanupAfter = now.AddSeconds(60);
                }
                if (now >= sampleAfter)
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
