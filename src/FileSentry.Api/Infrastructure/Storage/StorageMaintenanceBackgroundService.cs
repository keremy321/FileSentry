using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Storage;

public sealed class StorageMaintenanceBackgroundService(
    IServiceScopeFactory scopeFactory,
    WorkerHealth health,
    IOptions<StorageMaintenanceOptions> options,
    TimeProvider timeProvider,
    ILogger<StorageMaintenanceBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        StorageMaintenanceOptions configuredOptions = options.Value;
        if (!configuredOptions.Enabled)
        {
            logger.LogInformation("Storage maintenance is disabled by configuration.");
            return;
        }

        try
        {
            // Lets the scanner recover stale claims before the first run.
            var startupDelay = TimeSpan.FromSeconds(configuredOptions.StartupDelaySeconds);
            health.Maintenance.WaitFor(startupDelay);
            await Task.Delay(startupDelay, timeProvider, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                health.Maintenance.Beat();
                try
                {
                    await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                    var runner = scope.ServiceProvider.GetRequiredService<StorageMaintenanceRunner>();
                    await runner.RunAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    // Exception messages may contain paths, so only the type is logged.
                    logger.LogError(
                        "Storage maintenance run failed ({ExceptionType}).",
                        exception.GetType().Name);
                }

                var interval = TimeSpan.FromMinutes(configuredOptions.IntervalMinutes);
                health.Maintenance.WaitFor(interval);
                await Task.Delay(interval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        logger.LogInformation("Storage maintenance stopped.");
    }
}
