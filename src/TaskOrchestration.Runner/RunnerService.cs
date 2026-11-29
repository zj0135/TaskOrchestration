using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Runner;

public sealed class RunnerService(IConfiguration configuration, StoragePaths paths, ILogger<RunnerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var client = new HttpClient { BaseAddress = new Uri(configuration["Runner:ApiBaseUrl"] ?? "http://localhost:5080"), Timeout = TimeSpan.FromSeconds(5) };
        logger.LogInformation("Runner started. Storage: {Storage}. M0 connectivity mode; work claiming starts in M1.", paths.Root);
        bool? lastAvailable = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                using var response = await client.GetAsync(ApiRoutes.Health, stoppingToken);
                var available = response.IsSuccessStatusCode;
                if (lastAvailable != available)
                    logger.LogInformation("API available: {Available}", available);
                lastAvailable = available;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                if (lastAvailable != false)
                    logger.LogWarning("API unavailable: {Error}", ex.Message);
                lastAvailable = false;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
