using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Storage;

public sealed class StorageMaintenanceBackgroundService(
    IServiceScopeFactory scopeFactory,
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
            await Task.Delay(
                TimeSpan.FromSeconds(configuredOptions.StartupDelaySeconds),
                timeProvider,
                stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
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

                await Task.Delay(
                    TimeSpan.FromMinutes(configuredOptions.IntervalMinutes),
                    timeProvider,
                    stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        logger.LogInformation("Storage maintenance stopped.");
    }
}
