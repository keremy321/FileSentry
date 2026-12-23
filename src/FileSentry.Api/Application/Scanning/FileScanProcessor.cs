using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Scanning;

public sealed class FileScanProcessor(
    FileScanWorkflowService workflow,
    IClamAvClient clamAvClient,
    StoragePathProvider storagePaths,
    IOptions<ClamAvOptions> clamAvOptions,
    ILogger<FileScanProcessor> logger)
{
    public Task<int> PrepareDurableWorkAsync(CancellationToken cancellationToken) =>
        workflow.PrepareDurableWorkAsync(cancellationToken);

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        FileScanJob? job = await workflow.TryClaimNextAsync(cancellationToken);
        if (job is null)
        {
            return false;
        }

        using IDisposable? logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["FileRecordId"] = job.FileRecordId,
            ["CorrelationId"] = job.CorrelationId,
            ["ScanAttemptNumber"] = job.AttemptNumber
        });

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
            logger.LogError(
                exception,
                "Unexpected scanner failure for file record {FileRecordId}.",
                job.FileRecordId);
            result = ClamAvScanResult.Failed(
                ScanFailureCode.Unknown,
                isRetryable: true);
        }

        await workflow.CompleteAndFinalizeAsync(job, result, cancellationToken);
        return true;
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
