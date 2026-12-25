using System.Data.Common;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Scanning;

public sealed class FileScannerBackgroundService(
    IServiceScopeFactory scopeFactory,
    ClamAvAvailability availability,
    ScanWakeUpSignal wakeUp,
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
        var recovery = new ScanRecoverySchedule(pollingInterval, timeProvider);
        bool isFirstRecovery = true;
        logger.LogInformation("The durable file scanner worker started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<FileScanProcessor>();
                int prepared = 0;
                if (recovery.DueIn == TimeSpan.Zero)
                {
                    // An idle worker needs only this one query.
                    DateTimeOffset? nextDue = await processor.GetNextDueTimeAsync(stoppingToken);
                    if (isFirstRecovery || nextDue <= timeProvider.GetUtcNow())
                    {
                        prepared = await processor.PrepareDurableWorkAsync(stoppingToken);
                        isFirstRecovery = false;
                        nextDue = await processor.GetNextDueTimeAsync(stoppingToken);
                    }

                    recovery.Completed(prepared, nextDue);
                }

                bool processed = await processor.ProcessNextAsync(stoppingToken);
                if (processor.LeftWork)
                {
                    recovery.RequestNow();
                }

                if (!processed && prepared == 0)
                {
                    // Until an upload, or until the next recovery or the next check of ClamAV is due.
                    TimeSpan nextRecovery = recovery.DueIn;
                    TimeSpan nextCheck = availability.NextCheckIn;
                    await wakeUp.WaitAsync(
                        nextCheck < nextRecovery ? nextCheck : nextRecovery,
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
                // A claim or a result may be left behind. Uploads do not shorten this delay.
                recovery.RequestNow();
                await Task.Delay(recovery.RepeatInterval, timeProvider, stoppingToken);
            }
        }

        logger.LogInformation("The durable file scanner worker stopped.");
    }
}
