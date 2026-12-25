using FileSentry.Api.Infrastructure.Correlation;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Storage;

// Runs one storage maintenance pass sequence under a global session-level advisory lock.
// Correctness comes from the per-item locks; the global lock only prevents duplicate work.
public sealed class StorageMaintenanceRunner(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    StorageReconciler reconciler,
    StorageRetentionService retention,
    StorageMaintenanceMetrics metrics,
    IOptions<StorageMaintenanceOptions> options,
    TimeProvider timeProvider,
    ILogger<StorageMaintenanceRunner> logger)
{
    public async Task<StorageMaintenanceReport> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StorageMaintenanceOptions configured = options.Value;
        var report = new StorageMaintenanceReport
        {
            CorrelationId = CorrelationIdPolicy.Create(),
            Mode = configured.Mode
        };
        long startedTimestamp = timeProvider.GetTimestamp();
        try
        {
            await RunAsync(report, configured, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A run stopped by the shutdown did not fail, but it did not check everything.
            report.Outcome = StorageMaintenanceOutcome.Incomplete;
            throw;
        }
        finally
        {
            // A run that reached its end already has the duration of its log line.
            if (report.Duration == TimeSpan.Zero)
            {
                report.Duration = timeProvider.GetElapsedTime(startedTimestamp);
            }

            metrics.Record(report);
        }

        return report;
    }

    private async Task RunAsync(
        StorageMaintenanceReport report,
        StorageMaintenanceOptions configured,
        CancellationToken cancellationToken)
    {
        // One connection for the whole run: the session lock and every per-item transaction
        // of the scoped services share it.
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            long runKey = StorageLockKeys.MaintenanceRunKey;
            bool acquired = await dbContext.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_lock({runKey}) AS \"Value\"")
                .SingleAsync(cancellationToken);
            if (!acquired)
            {
                logger.LogInformation(
                    "Storage maintenance run skipped because another run holds the maintenance lock.");
                report.Outcome = StorageMaintenanceOutcome.Skipped;
                return;
            }

            report.LockAcquired = true;
            try
            {
                await RunPassesAsync(report, configured, cancellationToken);
            }
            finally
            {
                await ReleaseRunLockAsync(runKey);
            }
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }

    private async Task RunPassesAsync(
        StorageMaintenanceReport report,
        StorageMaintenanceOptions configured,
        CancellationToken cancellationToken)
    {
        long startedTimestamp = timeProvider.GetTimestamp();
        var run = new StorageMaintenanceRun(
            report,
            configured,
            timeProvider.GetUtcNow(),
            logger);
        logger.LogInformation(
            "Storage maintenance run {MaintenanceCorrelationId} started in {MaintenanceMode} mode.",
            run.CorrelationId,
            report.Mode);

        run.TempRootVerified = VerifyRoot(run, StorageArea.Temp, storagePaths.TempRootPath);
        run.QuarantineRootVerified = VerifyRoot(
            run,
            StorageArea.Quarantine,
            storagePaths.QuarantineRootPath);
        run.CleanRootVerified = VerifyRoot(run, StorageArea.Clean, storagePaths.CleanRootPath);

        if (run.TempRootVerified)
        {
            await retention.CleanTempAsync(run, cancellationToken);
        }

        // Record checks and failed-scan retention need both roots. The flags are re-read before
        // each pass because an area whose enumeration fails is excluded for the rest of the run.
        if (run.QuarantineRootVerified && run.CleanRootVerified)
        {
            await reconciler.CheckRecordsAsync(run, cancellationToken);
        }

        if (run.QuarantineRootVerified)
        {
            await reconciler.CheckEntriesAsync(run, StorageArea.Quarantine, cancellationToken);
        }

        if (run.CleanRootVerified)
        {
            await reconciler.CheckEntriesAsync(run, StorageArea.Clean, cancellationToken);
        }

        // Retention re-verifies both roots again immediately before each removal.
        if (run.QuarantineRootVerified && run.CleanRootVerified)
        {
            await retention.ApplyFailedScanRetentionAsync(run, cancellationToken);
        }

        // Runs after the entry passes so leftover bytes of deleted records are removed first.
        // It touches no bytes, so it proceeds even when a storage area is unverifiable.
        await retention.PurgeDeletedRecordsAsync(run, cancellationToken);

        report.Duration = timeProvider.GetElapsedTime(startedTimestamp);
        report.Outcome = run.IsComplete
            ? StorageMaintenanceOutcome.Complete
            : StorageMaintenanceOutcome.Incomplete;
        logger.LogInformation(
            "Storage maintenance run {CorrelationId} completed in {DurationMilliseconds} ms: {DetectedCount} detected, {ResolvedCount} resolved. Findings={Findings}",
            run.CorrelationId,
            (long)report.Duration.TotalMilliseconds,
            report.TotalDetected,
            report.TotalResolved,
            report.FormatFindings());
    }

    private bool VerifyRoot(StorageMaintenanceRun run, StorageArea area, string path)
    {
        try
        {
            StorageInspector.VerifyRoot(path);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            run.Count(StorageFinding.UnverifiableRoot);
            logger.LogError(
                "Storage area {StorageArea} could not be verified ({ExceptionType}); dependent checks were skipped. CorrelationId={CorrelationId}",
                area,
                exception.GetType().Name,
                run.CorrelationId);
            return false;
        }
    }

    // Explicit unlock: Npgsql resets pooled connections lazily, so a session lock would
    // otherwise outlive the run while the connection idles in the pool.
    private async Task ReleaseRunLockAsync(long runKey)
    {
        try
        {
            dbContext.ChangeTracker.Clear();
            await dbContext.Database
                .SqlQuery<bool>($"SELECT pg_advisory_unlock({runKey}) AS \"Value\"")
                .SingleAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "The storage maintenance lock could not be released explicitly ({ExceptionType}); it is released when the database session ends.",
                exception.GetType().Name);
        }
    }
}
