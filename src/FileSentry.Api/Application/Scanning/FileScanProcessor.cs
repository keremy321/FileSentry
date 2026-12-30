using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Scanning;

public sealed class FileScanProcessor(
    FileScanWorkflowService workflow,
    IClamAvClient clamAvClient,
    ClamAvAvailability availability,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    IOptions<ClamAvOptions> clamAvOptions,
    ILogger<FileScanProcessor> logger,
    ScanMetrics? metrics = null,
    WorkerHealth? health = null,
    ScanSpaceGuard? spaceGuard = null,
    ClamAvSelfTest? selfTest = null)
{
    // True if the last claimed file is not finished: another attempt is planned, its result or its
    // promotion waits, or its infected bytes remain. GetNextDueTimeAsync did not know about it yet.
    public bool LeftWork { get; private set; }

    // In storage that is not verified, files can look missing, so no work is done and no record changes.
    public async Task<int> PrepareDurableWorkAsync(CancellationToken cancellationToken) =>
        storageIdentity.IsVerified()
            ? await workflow.PrepareDurableWorkAsync(cancellationToken)
            : 0;

    public Task<DateTimeOffset?> GetNextDueTimeAsync(CancellationToken cancellationToken) =>
        workflow.GetNextDueTimeAsync(cancellationToken);

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        LeftWork = false;
        // The storage comes second: the worker sleeps until the next check of ClamAV is due, so that check
        // must not be left out.
        if (!await CanClaimAsync(cancellationToken) || !storageIdentity.IsVerified())
        {
            return false;
        }

        // The self-test may just have found out the same, also if the space was too low only for a moment. The check above
        // repeats it at every look, so this is never an old result.
        if (selfTest?.LacksSpace == true || spaceGuard?.HasSpaceToStart() == false)
        {
            // The files keep their status and use up no attempt. The worker looks again after its polling interval.
            if (await workflow.HasClaimableFileAsync(cancellationToken))
            {
                ReportThatFilesWaitForSpace();
            }

            return false;
        }

        long claimStarted = metrics?.GetTimestamp() ?? 0;
        FileScanJob? job = await workflow.TryClaimNextAsync(cancellationToken);
        if (job is null)
        {
            return false;
        }

        LeftWork = true;
        metrics?.RecordClaim(claimStarted);
        health?.Scanner.Beat();
        using IDisposable? logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["FileRecordId"] = job.FileRecordId,
            ["CorrelationId"] = job.CorrelationId,
            ["ScanAttemptNumber"] = job.AttemptNumber
        });

        long scanStarted = metrics?.GetTimestamp() ?? 0;
        ClamAvScanResult result;
        try
        {
            string quarantinePath = storagePaths.GetQuarantinePath(job.StorageName);
            StoredFileStatus status = StoredFileOpener.TryOpenRead(
                quarantinePath,
                job.ExpectedSizeBytes,
                clamAvOptions.Value.StreamChunkSizeBytes,
                out FileStream? opened);
            await using FileStream? content = opened;
            if (!(content is null
                ? await workflow.IsStorageVerifiedAsync(cancellationToken)
                : storageIdentity.IsVerified()))
            {
                // The storage changed after the claim. The file waits, and the attempt is given back.
                await workflow.ReleaseClaimAsync(job, ScanFailureCode.StorageError);
                return false;
            }

            if (content is null)
            {
                logger.LogError(
                    "Quarantined content could not be opened for file record {FileRecordId} ({StoredFileStatus}).",
                    job.FileRecordId,
                    status);
                result = GetOpenFailure(status);
            }
            else
            {
                result = await clamAvClient.ScanAsync(content, cancellationToken);
                if (result.CountsAsAttempt)
                {
                    availability.ReportConnected();
                }

                if (result is { LackedSpace: true, CountsAsAttempt: true })
                {
                    spaceGuard?.WarnAboutScan();
                    metrics?.RecordSpaceShortage(duringScan: true);
                }

                if (result is
                    {
                        Result: ScanAttemptResult.Clean or ScanAttemptResult.Infected,
                        ScannerVersion: not null
                    })
                {
                    availability.ReportAnswered();
                }

                if (result.Result is not (
                        ScanAttemptResult.Clean
                        or ScanAttemptResult.Infected
                        or ScanAttemptResult.Failed))
                {
                    result = ClamAvScanResult.Failed(
                        ScanFailureCode.Unknown,
                        isRetryable: true);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Quarantined content could not be scanned for file record {FileRecordId} ({ExceptionType}).",
                job.FileRecordId,
                exception.GetType().Name);
            result = ClamAvScanResult.Failed(
                ScanFailureCode.StorageError,
                isRetryable: true);
        }
        catch (Exception exception)
        {
            // The message could carry a path or content, so only the type and code are logged.
            logger.LogError(
                "Unexpected scanner failure for file record {FileRecordId} ({ExceptionType}, error {ErrorCode}).",
                job.FileRecordId,
                exception.GetType().Name,
                exception.HResult);
            result = ClamAvScanResult.Failed(
                ScanFailureCode.Unknown,
                isRetryable: true);
        }

        if (result is { Result: ScanAttemptResult.Failed, CountsAsAttempt: false })
        {
            if (result.LackedSpace)
            {
                // The space got too low only after the checks above.
                ReportThatFilesWaitForSpace();
            }
            else
            {
                availability.ReportConnectionFailed();
            }

            await workflow.ReleaseClaimAsync(job, result.FailureCode);
            return false;
        }

        metrics?.RecordScan(scanStarted);
        LeftWork = !await workflow.CompleteAndFinalizeAsync(job, result, cancellationToken)
            || workflow.FinalizedFileNeedsWork;
        return true;
    }

    private void ReportThatFilesWaitForSpace()
    {
        spaceGuard?.WarnThatFilesWait();
        metrics?.RecordSpaceShortage(duringScan: false);
    }

    // ClamAV must have answered directly before a file is claimed: to a check, or after the scan of the
    // file before. While it does not answer, files keep their status and use up no attempt. An idle
    // worker only makes the regular check.
    private async Task<bool> CanClaimAsync(CancellationToken cancellationToken)
    {
        if (availability.TryUseRecentAnswer())
        {
            return true;
        }

        if (availability.NextCheckIn == TimeSpan.Zero)
        {
            // If a file waits, the scan still tests ClamAV before it sends anything.
            return await availability.CheckWhileIdleAsync(cancellationToken);
        }

        return availability.LastCheck is { IsAvailable: true }
            && await workflow.HasClaimableFileAsync(cancellationToken)
            && await availability.CheckAsync(cancellationToken);
    }

    // An unreadable or unsafe file is retried within the bounded scan attempts, because the cause
    // can be temporary. Its bytes stay in quarantine and charged either way.
    private static ClamAvScanResult GetOpenFailure(StoredFileStatus status) => status switch
    {
        StoredFileStatus.Missing => ClamAvScanResult.Failed(
            ScanFailureCode.FileMissing,
            isRetryable: false),
        StoredFileStatus.UnexpectedSize => ClamAvScanResult.Failed(
            ScanFailureCode.StorageError,
            isRetryable: false),
        _ => ClamAvScanResult.Failed(
            ScanFailureCode.StorageError,
            isRetryable: true)
    };
}
