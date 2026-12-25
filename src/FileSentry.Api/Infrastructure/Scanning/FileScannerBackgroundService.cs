using System.Data.Common;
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
                // Exception messages may contain paths, so only the type and code are logged. The HResult
                // of database errors is always the same, so they are named by their SQLSTATE.
                object errorCode = exception.GetBaseException() is DbException { SqlState: { } sqlState }
                    ? sqlState
                    : exception.HResult;
                logger.LogError(
                    "The durable file scanner worker iteration failed ({ExceptionType}, error {ErrorCode}).",
                    exception.GetType().Name,
                    errorCode);
                await Task.Delay(pollingInterval, timeProvider, stoppingToken);
            }
        }

        logger.LogInformation("The durable file scanner worker stopped.");
    }
}
