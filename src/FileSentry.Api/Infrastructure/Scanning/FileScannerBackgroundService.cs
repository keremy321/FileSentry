using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Scanning;

public sealed class FileScannerBackgroundService(
    IServiceScopeFactory scopeFactory,
    ClamAvAvailability availability,
    IOptions<ScannerWorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<FileScannerBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ScannerWorkerOptions configuredOptions = options.Value;
        if (!configuredOptions.Enabled)
        {
            logger.LogInformation("The file scanner worker is disabled by configuration.");
            return;
        }

        var pollingInterval = TimeSpan.FromMilliseconds(configuredOptions.PollingIntervalMilliseconds);
        logger.LogInformation("The durable file scanner worker started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<FileScanProcessor>();
                int prepared = await processor.PrepareDurableWorkAsync(stoppingToken);
                bool processed = await processor.ProcessNextAsync(stoppingToken);
                if (!processed && prepared == 0)
                {
                    // A long polling interval must not delay the next check of ClamAV.
                    TimeSpan nextCheck = availability.NextCheckIn;
                    await Task.Delay(
                        nextCheck < pollingInterval ? nextCheck : pollingInterval,
                        timeProvider,
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Exception messages may contain paths, so only the type and code are logged.
                logger.LogError(
                    "The durable file scanner worker iteration failed ({ExceptionType}, error {ErrorCode}).",
                    exception.GetType().Name,
                    exception.HResult);
                await Task.Delay(pollingInterval, timeProvider, stoppingToken);
            }
        }

        logger.LogInformation("The durable file scanner worker stopped.");
    }
}
