using FileSentry.Api.Infrastructure.Correlation;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Storage;

// Runs the storage maintenance passes under a global session-level advisory lock until they are
// finished or the time limit is reached. The next run then continues.
// Correctness comes from the per-item locks; the global lock only prevents duplicate work.
public sealed class StorageMaintenanceRunner(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    StorageReconciler reconciler,
    StorageRetentionService retention,
    StorageMaintenanceMetrics metrics,
    StorageMaintenanceState state,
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
            report.Outcome = StorageMaintenanceOutcome.Stopped;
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
        if (!await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken))
        {
            logger.LogError(
                "Storage maintenance run skipped because storage is not verified as the storage of this installation.");
            // Its position belongs to storage that was replaced, so the next run starts again.
            state.UnfinishedCheck = null;
            report.Outcome = StorageMaintenanceOutcome.Skipped;
            return;
        }

        StorageMaintenanceCheck check = state.UnfinishedCheck ?? new StorageMaintenanceCheck();
        // Only a run that ends normally puts it back, so after an error the check starts again.
        state.UnfinishedCheck = null;
        if (check.Report is not null)
        {
            report.ContinueFrom(check.Report);
        }

        var run = new StorageMaintenanceRun(report, check, configured, storagePaths, storageIdentity, timeProvider, logger);
        logger.LogInformation(
            "Storage maintenance run {MaintenanceCorrelationId} started in {MaintenanceMode} mode.",
            run.CorrelationId,
            report.Mode);
        if (check.Report is not null)
        {
            logger.LogInformation(
                "Storage maintenance run {MaintenanceCorrelationId} continues the check of the last run with the pass {MaintenancePass}.",
                run.CorrelationId,
                check.Pass);
        }

        run.VerifyArea(StorageArea.Temp);
        run.VerifyArea(StorageArea.Quarantine);
        run.VerifyArea(StorageArea.Clean);

        bool isStorageVerified = true;
        while (check.Pass != StorageMaintenancePass.Finished)
        {
            // Also for the passes that only change records.
            isStorageVerified = await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken);
            if (!isStorageVerified)
            {
                break;
            }

            if (await RunPassAsync(run, check.Pass, cancellationToken))
            {
                check.Pass++;
            }

            if (run.IsTimeUp)
            {
                break;
            }
        }

        report.Duration = run.Elapsed;
        bool isFinished = check.Pass == StorageMaintenancePass.Finished;
        if (isFinished && run.AreAllAreasVerified && !check.LeftUnchecked)
        {
            report.Outcome = StorageMaintenanceOutcome.Complete;
            logger.LogInformation(
                "Storage maintenance run {CorrelationId} completed in {DurationMilliseconds} ms: {DetectedCount} detected, {ResolvedCount} resolved. Findings={Findings}",
                run.CorrelationId,
                (long)report.Duration.TotalMilliseconds,
                report.TotalDetected,
                report.TotalResolved,
                report.FormatFindings());
            return;
        }

        report.Outcome = StorageMaintenanceOutcome.Incomplete;
        bool continues = !isFinished && run.AreAllAreasVerified && isStorageVerified;
        if (continues)
        {
            check.Report = report;
            state.UnfinishedCheck = check;
        }

        // Scripts and guides search for "completed" and "Findings=none", so neither may appear here.
        logger.LogInformation(
            "Storage maintenance run {CorrelationId} ended incomplete after {DurationMilliseconds} ms: {DetectedCount} detected, {ResolvedCount} resolved so far. {Reason} FoundSoFar={Findings}",
            run.CorrelationId,
            (long)report.Duration.TotalMilliseconds,
            report.TotalDetected,
            report.TotalResolved,
            continues
                ? "It reached its time limit, and the next run continues."
                : "A part could not be checked, and the next run starts again.",
            report.FormatFindings());
    }

    // Returns false if the pass is not finished because the time is up.
    private async Task<bool> RunPassAsync(
        StorageMaintenanceRun run,
        StorageMaintenancePass pass,
        CancellationToken cancellationToken)
    {
        // Read before each pass because an area whose enumeration fails is excluded for the rest of
        // the run.
        bool quarantine = run.IsVerified(StorageArea.Quarantine);
        bool clean = run.IsVerified(StorageArea.Clean);
        switch (pass)
        {
            case StorageMaintenancePass.Temp:
                if (run.IsVerified(StorageArea.Temp))
                {
                    await retention.CleanTempAsync(run, cancellationToken);
                }

                return true;

            // Record checks and failed-scan retention need both roots.
            case StorageMaintenancePass.Records:
                return !quarantine || !clean || await reconciler.CheckRecordsAsync(run, cancellationToken);
            case StorageMaintenancePass.Quarantine:
                return !quarantine
                    || await reconciler.CheckEntriesAsync(run, StorageArea.Quarantine, cancellationToken);
            case StorageMaintenancePass.Clean:
                return !clean
                    || await reconciler.CheckEntriesAsync(run, StorageArea.Clean, cancellationToken);

            // Retention re-verifies both roots again immediately before each removal.
            case StorageMaintenancePass.FailedScans:
                return !quarantine || !clean
                    || await retention.ApplyFailedScanRetentionAsync(run, cancellationToken);

            // Runs after the entry passes so leftover bytes of deleted records are removed first.
            // It touches no bytes, so it proceeds even when a storage area is unverifiable.
            case StorageMaintenancePass.DeletedRecords:
                await retention.PurgeDeletedRecordsAsync(run, cancellationToken);
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(pass));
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
