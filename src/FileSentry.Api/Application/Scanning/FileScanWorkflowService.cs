using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Correlation;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Scanning;

public sealed class FileScanWorkflowService(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    StorageCapacityGuard capacityGuard,
    AuditEventWriter auditWriter,
    FileFormatValidator formatValidator,
    IOptions<ScannerWorkerOptions> options,
    TimeProvider timeProvider,
    ILogger<FileScanWorkflowService> logger,
    StoredFilePromotionObserver? promotionObserver = null,
    StorageDisk? storageDisk = null,
    ScanMetrics? metrics = null,
    WorkerHealth? health = null,
    ClamAvSelfTest? selfTest = null)
{
    private const int RecoveryBatchSize = 100;

    // So many failures in a row are most likely a problem of all of storage. The batch then ends, so
    // that a slow error, such as a failing disk, cannot keep the worker from scanning new files.
    private const int MaximumUnreadableInARow = 5;

    private readonly StorageDisk _disk = storageDisk ?? StorageDisk.Default;

    // Of the last deferred promotion, only for the metrics. Null while a promotion waits for ClamAV.
    private PromotionDeferral? _deferral;

    // The attempt that this instance claimed last, with the failed self-tests of ClamAV until then.
    private (Guid AttemptId, long Failures)? _claim;

    // Whether the file that was finalized last still needs work: its scan failed and will be repeated, or
    // it is infected and its bytes could not be deleted.
    public bool FinalizedFileNeedsWork { get; private set; }

    public async Task<int> PrepareDurableWorkAsync(CancellationToken cancellationToken)
    {
        int recovered = await RecoverCompletedAndStaleJobsAsync(cancellationToken);
        int cleaned = await CleanupInfectedFilesAsync(cancellationToken);
        int requeued = await RequeueDueFailuresAsync(cancellationToken);
        return recovered + cleaned + requeued;
    }

    // The earliest time at which PrepareDurableWorkAsync has something to do, in the past if it has work
    // now, and null if nothing waits. One query with the conditions of all its parts, except for planned
    // attempts that are not allowed anymore: those need PrepareDurableWorkAsync once after a restart.
    // Infected bytes are always due. A constant or a LIMIT there would make PostgreSQL read the whole table,
    // because it expects to find many such files soon.
    public Task<DateTimeOffset?> GetNextDueTimeAsync(CancellationToken cancellationToken)
    {
        TimeSpan stuckTimeout = TimeSpan.FromSeconds(options.Value.StuckJobTimeoutSeconds);
        return dbContext.Database
            .SqlQuery<DateTimeOffset?>($"""
                SELECT LEAST(
                    (SELECT min("NextScanAttemptAtUtc") FROM "FileRecords" WHERE "Status" = 'ScanFailed'),
                    (SELECT min(CASE
                         WHEN a."CompletedAtUtc" IS NULL THEN f."ScanningStartedAtUtc" + {stuckTimeout}
                         ELSE COALESCE(f."NextScanAttemptAtUtc", 'epoch') END)
                     FROM "FileRecords" AS f
                     LEFT JOIN "ScanAttempts" AS a ON a."Id" = f."ActiveScanAttemptId"
                     WHERE f."Status" = 'Scanning'),
                    (SELECT min(LEAST("ScanCompletedAtUtc", 'epoch'))
                     FROM "FileRecords"
                     WHERE "Status" = 'Infected' AND "StorageState" <> 'Deleted')) AS "Value"
                """)
            .SingleAsync(cancellationToken);
    }

    public Task<bool> HasClaimableFileAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        return dbContext.FileRecords.AnyAsync(
            record => record.Status == FileRecordStatus.PendingScan
                && (record.NextScanAttemptAtUtc == null || record.NextScanAttemptAtUtc <= now),
            cancellationToken);
    }

    public async Task<FileScanJob?> TryClaimNextAsync(CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        DateTimeOffset now = timeProvider.GetUtcNow();
        string pendingStatus = FileRecordStatus.PendingScan.ToString();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        FileRecord? record = await dbContext.FileRecords
            .FromSqlInterpolated($$"""
                SELECT f.*
                FROM "FileRecords" AS f
                WHERE f."Status" = {{pendingStatus}}
                  AND (f."NextScanAttemptAtUtc" IS NULL OR f."NextScanAttemptAtUtc" <= {{now}})
                ORDER BY COALESCE(f."NextScanAttemptAtUtc", f."CreatedAtUtc"), f."CreatedAtUtc", f."Id"
                FOR UPDATE SKIP LOCKED
                LIMIT 1
                """)
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            return null;
        }

        Guid attemptId = Guid.NewGuid();
        _claim = (attemptId, selfTest?.Failures ?? 0);
        int attemptNumber = checked(record.ScanAttemptCount + 1);
        record.CorrelationId ??= CorrelationIdPolicy.Create();
        record.Status = FileRecordStatus.Scanning;
        record.ScanAttemptCount = attemptNumber;
        record.ActiveScanAttemptId = attemptId;
        record.ScanningStartedAtUtc = now;
        record.NextScanAttemptAtUtc = null;
        record.ScanCompletedAtUtc = null;
        record.DetectionName = null;
        record.LastScanFailureCode = null;
        record.UpdatedAtUtc = now;

        dbContext.ScanAttempts.Add(new ScanAttempt
        {
            Id = attemptId,
            FileRecordId = record.Id,
            AttemptNumber = attemptNumber,
            StartedAtUtc = now,
            Result = ScanAttemptResult.InProgress
        });
        auditWriter.Add(
            AuditEventType.ScanStarted,
            record.CorrelationId,
            fileRecordId: record.Id,
            previousStatus: FileRecordStatus.PendingScan,
            newStatus: FileRecordStatus.Scanning);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "File {FileRecordId} scan attempt {AttemptNumber} transitioned from {PreviousStatus} to {NewStatus}. CorrelationId={CorrelationId}",
            record.Id,
            attemptNumber,
            FileRecordStatus.PendingScan,
            FileRecordStatus.Scanning,
            record.CorrelationId);

        return new FileScanJob(
            record.Id,
            attemptId,
            attemptNumber,
            record.StorageName,
            record.SizeBytes,
            record.CorrelationId);
    }

    // Undoes a claim whose scan says nothing about the file. The file waits again at its old place and
    // the attempt is not counted. The claim can already be lost to a delete or to the recovery of
    // stale claims; then nothing changes. Not cancelable, because a claim that stays behind when the
    // host stops is later counted as interrupted.
    public async Task ReleaseClaimAsync(FileScanJob job, ScanFailureCode? failureCode)
    {
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(CancellationToken.None);
        FileRecord? record = await LockFileAsync(job.FileRecordId, CancellationToken.None);
        ScanAttempt? attempt = await dbContext.ScanAttempts.SingleOrDefaultAsync(
            candidate => candidate.Id == job.ScanAttemptId,
            CancellationToken.None);
        if (record is null
            || record.Status != FileRecordStatus.Scanning
            || record.ActiveScanAttemptId != job.ScanAttemptId
            || attempt is null
            || attempt.CompletedAtUtc is not null)
        {
            return;
        }

        UndoAttempt(record, attempt, failureCode, timeProvider.GetUtcNow());
        await dbContext.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }

    private void UndoAttempt(
        FileRecord record,
        ScanAttempt attempt,
        ScanFailureCode? failureCode,
        DateTimeOffset now)
    {
        // The next claim uses the same attempt number.
        dbContext.ScanAttempts.Remove(attempt);
        record.Status = FileRecordStatus.PendingScan;
        record.ScanAttemptCount = attempt.AttemptNumber - 1;
        record.NextScanAttemptAtUtc = null;
        record.UpdatedAtUtc = now;
        ClearActiveClaim(record);
        auditWriter.Add(
            AuditEventType.ScanFailed,
            GetOrCreateCorrelationId(record),
            fileRecordId: record.Id,
            previousStatus: FileRecordStatus.Scanning,
            newStatus: FileRecordStatus.PendingScan,
            failureCode: failureCode,
            durationMilliseconds: Math.Max(0, (long)(now - attempt.StartedAtUtc).TotalMilliseconds));
        logger.LogInformation(
            "File {FileRecordId} waits again because it was not scanned, or the result does not count ({FailureCode}). The attempt does not count. CorrelationId={CorrelationId}",
            record.Id,
            failureCode,
            record.CorrelationId);
    }

    public async Task<bool> CompleteAndFinalizeAsync(
        FileScanJob job,
        ClamAvScanResult result,
        CancellationToken cancellationToken)
    {
        long startedTimestamp = metrics?.GetTimestamp() ?? 0;
        bool persisted = await PersistScanResultAsync(job, result, cancellationToken);
        return persisted
            && await FinalizeCompletedAttemptAsync(
                    job.FileRecordId,
                    result.Result == ScanAttemptResult.Clean,
                    startedTimestamp,
                    cancellationToken)
                == FinalizationOutcome.Finalized;
    }

    private async Task<bool> PersistScanResultAsync(
        FileScanJob job,
        ClamAvScanResult result,
        CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        FileRecord? record = await LockFileAsync(job.FileRecordId, cancellationToken);
        if (record is null
            || record.Status != FileRecordStatus.Scanning
            || record.ActiveScanAttemptId != job.ScanAttemptId)
        {
            return false;
        }

        ScanAttempt? attempt = await dbContext.ScanAttempts.SingleOrDefaultAsync(
            candidate => candidate.Id == job.ScanAttemptId,
            cancellationToken);
        if (attempt is null)
        {
            return false;
        }

        if (attempt.CompletedAtUtc is null)
        {
            attempt.CompletedAtUtc = timeProvider.GetUtcNow();
            attempt.Result = result.Result;
            attempt.FailureCode = result.FailureCode;
            attempt.IsRetryable = result.IsRetryable;
            attempt.DetectionName = BoundMetadata(result.DetectionName);
            attempt.ScannerVersion = BoundMetadata(result.ScannerVersion);
            record.LastScannerVersion = attempt.ScannerVersion;
            record.UpdatedAtUtc = timeProvider.GetUtcNow();
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<int> RecoverCompletedAndStaleJobsAsync(
        CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        DateTimeOffset now = timeProvider.GetUtcNow();
        DateTimeOffset staleBefore = now.AddSeconds(-options.Value.StuckJobTimeoutSeconds);
        // Includes deferred promotions, once they are due again. Clean results come last, because
        // only they can be deferred for lack of space and end the loop below.
        var completed = await (
                from record in dbContext.FileRecords.AsNoTracking()
                join attempt in dbContext.ScanAttempts.AsNoTracking()
                    on record.ActiveScanAttemptId equals (Guid?)attempt.Id
                where record.Status == FileRecordStatus.Scanning
                    && attempt.CompletedAtUtc != null
                    && (record.NextScanAttemptAtUtc == null || record.NextScanAttemptAtUtc <= now)
                orderby attempt.Result == ScanAttemptResult.Clean,
                    record.NextScanAttemptAtUtc ?? attempt.CompletedAtUtc
                select new { record.Id, IsClean = attempt.Result == ScanAttemptResult.Clean })
            .Take(RecoveryBatchSize)
            .ToListAsync(cancellationToken);
        int recovered = 0;
        int unreadableInARow = 0;
        foreach (var file in completed)
        {
            FinalizationOutcome outcome = await FinalizeCompletedAttemptAsync(
                file.Id, file.IsClean, metrics?.GetTimestamp() ?? 0, cancellationToken);
            if (outcome is FinalizationOutcome.Finalized or FinalizationOutcome.ScanRepeated)
            {
                recovered++;
            }

            unreadableInARow = outcome == FinalizationOutcome.PromotionUnreadable ? unreadableInARow + 1 : 0;
            if (outcome == FinalizationOutcome.PromotionDeferred || unreadableInARow == MaximumUnreadableInARow)
            {
                // The rest would most likely not fit, wait for ClamAV, or fail, either. This cannot starve another file:
                // the deferred ones move behind every file that is already due, so each poll starts
                // with the next one.
                break;
            }
        }

        dbContext.ChangeTracker.Clear();
        List<Guid> staleIds = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.Status == FileRecordStatus.Scanning
                && record.ScanningStartedAtUtc <= staleBefore
                // A completed attempt is finalized above, never treated as interrupted.
                && !dbContext.ScanAttempts.Any(attempt =>
                    attempt.Id == record.ActiveScanAttemptId
                    && attempt.CompletedAtUtc != null))
            .OrderBy(record => record.ScanningStartedAtUtc)
            .Select(record => record.Id)
            .Take(RecoveryBatchSize)
            .ToListAsync(cancellationToken);
        foreach (Guid fileRecordId in staleIds)
        {
            if (await FailStaleAttemptAsync(fileRecordId, staleBefore, cancellationToken))
            {
                recovered++;
            }
        }

        return recovered;
    }

    private async Task<bool> FailStaleAttemptAsync(
        Guid fileRecordId,
        DateTimeOffset staleBefore,
        CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        FileRecord? record = await LockFileAsync(fileRecordId, cancellationToken);
        if (record is null
            || record.Status != FileRecordStatus.Scanning
            || record.ScanningStartedAtUtc > staleBefore)
        {
            return false;
        }

        ScanAttempt? attempt = record.ActiveScanAttemptId is Guid attemptId
            ? await dbContext.ScanAttempts.SingleOrDefaultAsync(
                candidate => candidate.Id == attemptId,
                cancellationToken)
            : null;
        if (attempt?.CompletedAtUtc is not null)
        {
            return false;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        if (attempt is null)
        {
            int recoveredAttemptNumber = checked(record.ScanAttemptCount + 1);
            attempt = new ScanAttempt
            {
                Id = Guid.NewGuid(),
                FileRecordId = record.Id,
                AttemptNumber = recoveredAttemptNumber,
                StartedAtUtc = record.ScanningStartedAtUtc ?? now,
                Result = ScanAttemptResult.InProgress
            };
            dbContext.ScanAttempts.Add(attempt);
            record.ScanAttemptCount = recoveredAttemptNumber;
        }

        attempt.CompletedAtUtc = now;
        attempt.Result = ScanAttemptResult.Failed;
        attempt.FailureCode = ScanFailureCode.WorkerInterrupted;
        attempt.IsRetryable = true;
        ApplyFailure(record, attempt, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        metrics?.RecordResult(record);
        return true;
    }

    private async Task<FinalizationOutcome> FinalizeCompletedAttemptAsync(
        Guid fileRecordId,
        bool isClean,
        long startedTimestamp,
        CancellationToken cancellationToken)
    {
        // Again, because the scan can be long ago. Before the transaction, because ClamAV can hang, and the owner could not
        // delete the file while its row is locked. The start of the API fails without a self-test, so it is missing only
        // in tests of this class.
        bool hasPassed = selfTest is null
            || (isClean && await selfTest.GetPassAsync(cancellationToken) is not null);
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        FileRecord? record = await LockFileAsync(fileRecordId, cancellationToken);
        if (record is null
            || record.Status != FileRecordStatus.Scanning
            || record.ActiveScanAttemptId is not Guid attemptId)
        {
            return FinalizationOutcome.NotFinalized;
        }

        ScanAttempt? attempt = await dbContext.ScanAttempts.SingleOrDefaultAsync(
            candidate => candidate.Id == attemptId,
            cancellationToken);
        if (attempt?.CompletedAtUtc is null)
        {
            return FinalizationOutcome.NotFinalized;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        TimeSpan? copyDuration = null;
        switch (attempt.Result)
        {
            case ScanAttemptResult.Clean:
                long copyStarted = metrics?.GetTimestamp() ?? 0;
                FinalizationOutcome outcome =
                    await FinalizeCleanAsync(record, attempt, hasPassed, now, cancellationToken);
                copyDuration = metrics?.GetElapsedTime(copyStarted);
                if (outcome != FinalizationOutcome.Finalized)
                {
                    // Persists only the time of the next promotion attempt and a failed flush, or that the
                    // file waits for a new scan, also while the host stops.
                    await dbContext.SaveChangesAsync(CancellationToken.None);
                    await transaction.CommitAsync(CancellationToken.None);
                    if (_deferral is { } deferral)
                    {
                        metrics?.RecordDeferral(deferral);
                    }

                    return outcome;
                }

                break;
            case ScanAttemptResult.Infected:
                await FinalizeInfectedAsync(record, attempt, now, cancellationToken);
                break;
            case ScanAttemptResult.Failed:
                ApplyFailure(record, attempt, now);
                break;
            default:
                return FinalizationOutcome.NotFinalized;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        // Only now, because the recovery repeats everything that was not committed. If the connection is lost
        // during the commit, a stored result can be missing in the metrics, but it never counts twice.
        metrics?.RecordResult(
            record,
            metrics.GetElapsedTime(startedTimestamp) - (copyDuration ?? TimeSpan.Zero),
            copyDuration);
        FinalizedFileNeedsWork = record.NextScanAttemptAtUtc is not null
            || record is { Status: FileRecordStatus.Infected, StorageState: not FileStorageState.Deleted };
        logger.LogInformation(
            "File {FileRecordId} scan attempt transitioned from {PreviousStatus} to {NewStatus} in {ScanDurationMilliseconds} ms with failure {FailureCode}. CorrelationId={CorrelationId}",
            record.Id,
            FileRecordStatus.Scanning,
            record.Status,
            GetDurationMilliseconds(attempt),
            attempt.FailureCode,
            record.CorrelationId);
        return FinalizationOutcome.Finalized;
    }

    // Any outcome other than Finalized means that the promotion was deferred, or that the file is scanned again.
    //
    // An earlier attempt may have been interrupted anywhere, so each one starts from what is in
    // storage. The order is always the same: a complete copy in clean storage, verified there and
    // on disk; then the original is removed; then the record becomes Clean. As long as the original
    // exists, each attempt makes its own copy: whether an older one was flushed, or could not be, is
    // not known.
    //
    // The row lock ends with the database connection, but a worker without it continues for a moment.
    // So an attempt also holds a file lock on the original, from before it looks at clean storage
    // until the original is removed or the attempt ends. Without an original nothing is copied.
    private async Task<FinalizationOutcome> FinalizeCleanAsync(
        FileRecord record,
        ScanAttempt attempt,
        bool hasPassed,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken))
        {
            DeferPromotion(record, attempt, now, PromotionDeferral.StorageNotVerified);
            return FinalizationOutcome.PromotionUnreadable;
        }

        // Every file that becomes Clean passes here. Only the state in memory counts now, because the row is locked.
        bool isTrusted = hasPassed && (selfTest is null || selfTest.HasValidPass);
        // Then ClamAV may have been wrong about this file already.
        bool needsNewScan = selfTest is not null
            && (_claim is { } claim && claim.AttemptId == attempt.Id
                ? selfTest.Failures != claim.Failures
                : selfTest.HasFailedSince(attempt.StartedAtUtc));
        if (!isTrusted && !needsNewScan)
        {
            DeferPromotion(record, attempt, now, reason: null);
            return FinalizationOutcome.PromotionDeferred;
        }

        StoredFileStatus? quarantine = null;
        StoredFileStatus? clean = null;
        // Held until the original is removed, because both copies exist until then.
        StorageCapacityGuard.Reservation? reservation = null;
        bool leavesSecondCopy = false;
        FileStream? copy = null;
        try
        {
            string quarantinePath = storagePaths.GetQuarantinePath(record.StorageName);
            string cleanPath = storagePaths.GetCleanPath(record.StorageName);
            string temporaryPath = storagePaths.GetPromotionPath(record.StorageName);
            quarantine = StoredFileOpener.TryOpenRead(
                quarantinePath,
                record.SizeBytes,
                bufferSize: 0,
                out FileStream? opened);
            // Closing the file ends the lock.
            await using FileStream? locked = opened;
            FileStream? original = opened;
            if (original is not null)
            {
                if (!TryLockOriginal(record, original))
                {
                    DeferPromotion(record, attempt, now, PromotionDeferral.Locked);
                    return FinalizationOutcome.PromotionUnreadable;
                }

                // Until then, another worker could remove it.
                if (StorageInspector.Probe(quarantinePath).Status == StorageProbeStatus.Absent)
                {
                    quarantine = StoredFileStatus.Missing;
                    original = null;
                }
                else if (OperatingSystem.IsLinux()
                    && !StoredFilePromotion.IsOpenFile(quarantinePath, original.SafeFileHandle))
                {
                    throw new IOException("The quarantined file was replaced during its promotion.");
                }
            }

            if (needsNewScan)
            {
                return EndUntrustedScan(record, attempt, now, original, quarantine);
            }

            clean = StoredFileOpener.Check(cleanPath, record.SizeBytes);
            if (clean == StoredFileStatus.Unsafe
                && StoredFilePromotion.AreSameFile(temporaryPath, cleanPath))
            {
                // Interrupted between the two names of a finished copy.
                StoredFilePromotion.Remove(temporaryPath);
                clean = StoredFileOpener.Check(cleanPath, record.SizeBytes);
            }

            if (quarantine == StoredFileStatus.Unreadable && clean != StoredFileStatus.Missing)
            {
                // An earlier promotion may already have moved the file. Scanning quarantine again
                // would then report it as missing, so wait until quarantine can be read.
                return DeferUnreadablePromotion(record, attempt, now, quarantine, clean);
            }

            if (original is not null && !await IsStillAcceptedAsync(original, cancellationToken))
            {
                RejectDocument(record, attempt, now);
                return FinalizationOutcome.Finalized;
            }

            if (original is not null
                && clean is StoredFileStatus.Missing
                    or StoredFileStatus.UnexpectedSize
                    or StoredFileStatus.Available)
            {
                await RemoveInterruptedCopyAsync(
                    record, original, temporaryPath, cleanPath, cancellationToken);
                // Also needed next to an older copy, which exists until the new one replaces it.
                reservation = capacityGuard.TryReservePromotion(record.SizeBytes);
                bool hasSpace = false;
                if (reservation is not null)
                {
                    (hasSpace, copy) = await TryCopyAsync(
                        record, original, quarantinePath, temporaryPath, cleanPath, cancellationToken);
                }

                if (!hasSpace)
                {
                    DeferPromotion(record, attempt, now, PromotionDeferral.LowSpace);
                    logger.Log(
                        capacityGuard.WarningFilter.GetLevel(
                            "promotion-space",
                            LogLevel.Warning,
                            LogLevel.Debug),
                        "Promotion of clean-scanned file {FileRecordId} was deferred because free storage space is too low or unknown. CorrelationId={CorrelationId}",
                        record.Id,
                        record.CorrelationId);
                    return FinalizationOutcome.PromotionDeferred;
                }

                if (copy is null)
                {
                    clean = StoredFileOpener.Check(cleanPath, record.SizeBytes);
                    return clean == StoredFileStatus.Unreadable
                        ? DeferUnreadablePromotion(record, attempt, now, quarantine, clean)
                        : throw new IOException("Clean storage holds other content for this file.");
                }

                // A copy that this one replaced is already counted.
                leavesSecondCopy = clean != StoredFileStatus.Available;
            }
            else if (original is not null || quarantine != StoredFileStatus.Missing)
            {
                throw new IOException("Clean-file promotion found an inconsistent storage state.");
            }

            // Only the file that is in clean storage now counts, whether it was copied just now or
            // by an attempt that was interrupted after it had removed the original. That attempt
            // had flushed it successfully, and there is nothing left to copy it from.
            (clean, FileStream? verifiedFile) =
                await OpenVerifiedCleanFileAsync(record, cleanPath, copy, cancellationToken);
            // Open until the original is removed, so that the check before it can compare the files.
            await using FileStream? verified = verifiedFile;
            if (clean == StoredFileStatus.Unreadable)
            {
                // Without a copy in quarantine, failing the attempt would lose a file that may
                // only be unreadable for a moment.
                return DeferUnreadablePromotion(record, attempt, now, quarantine, clean);
            }

            if (verified is null)
            {
                throw new IOException("The promoted file is not the file that was uploaded.");
            }

            // Otherwise checked above.
            if (original is null && !await IsStillAcceptedAsync(verified, cancellationToken))
            {
                RejectDocument(record, attempt, now);
                return FinalizationOutcome.Finalized;
            }

            await TryRemoveUnneededTemporaryCopyAsync(
                record, temporaryPath, cleanPath, verified, cancellationToken);
            if (original is not null)
            {
                promotionObserver?.Invoke(StoredFilePromotionStep.RemovingOriginal);
                StoredFilePromotion.EnsureOriginalIsNotNeeded(
                    original.SafeFileHandle,
                    cleanPath,
                    verified.SafeFileHandle);
                promotionObserver?.Invoke(StoredFilePromotionStep.OriginalUnneeded);
                // The new copy must be in the storage of this installation.
                if (!await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken))
                {
                    DeferPromotion(record, attempt, now, PromotionDeferral.StorageNotVerified);
                    return FinalizationOutcome.PromotionUnreadable;
                }

                if (!TryRemoveOriginal(record, original, quarantinePath))
                {
                    DeferPromotion(record, attempt, now, PromotionDeferral.NotWritable);
                    return FinalizationOutcome.PromotionUnreadable;
                }

                leavesSecondCopy = false;
                promotionObserver?.Invoke(StoredFilePromotionStep.OriginalRemoved);
            }

            record.Status = FileRecordStatus.Clean;
            record.StorageState = FileStorageState.Clean;
            record.ScanCompletedAtUtc = now;
            record.NextScanAttemptAtUtc = null;
            record.UpdatedAtUtc = now;
            record.DetectionName = null;
            record.LastScanFailureCode = null;
            attempt.FailureCode = null;
            ClearActiveClaim(record);
            auditWriter.Add(
                AuditEventType.ScanClean,
                GetOrCreateCorrelationId(record),
                fileRecordId: record.Id,
                previousStatus: FileRecordStatus.Scanning,
                newStatus: FileRecordStatus.Clean,
                durationMilliseconds: GetDurationMilliseconds(attempt));
        }
        catch (Exception exception) when (
            exception is StorageFlushException
            || (attempt.FailureCode is not null && IsOperatingSystemError(exception)))
        {
            // The original was not removed, and the next attempt makes a new copy: flushing this one
            // again could succeed although its data is lost. That does not depend on the failure
            // code, which is lost if it cannot be committed. The code only makes later errors of the
            // operating system wait as well, because a disk that fails often becomes read-only.
            attempt.FailureCode = ScanFailureCode.StorageError;
            DeferPromotion(record, attempt, now, PromotionDeferral.FlushFailed);
            logger.Log(
                capacityGuard.WarningFilter.GetLevel(
                    "promotion-flush",
                    LogLevel.Error,
                    LogLevel.Debug),
                "Promotion of clean-scanned file {FileRecordId} was deferred because a flush to disk failed, now or at an earlier attempt ({ExceptionType}, error {ErrorCode}). CorrelationId={CorrelationId}",
                record.Id,
                exception.GetType().Name,
                exception.HResult,
                record.CorrelationId);
            return FinalizationOutcome.PromotionUnreadable;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            int? storageError = StoredFilePromotion.GetStorageError(exception);
            bool isVerified = await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken);
            if (storageError is not null || !isVerified || !AreAreasAvailable())
            {
                DeferPromotion(
                    record,
                    attempt,
                    now,
                    isVerified ? GetDeferral(storageError) : PromotionDeferral.StorageNotVerified);
                logger.Log(
                    capacityGuard.WarningFilter.GetLevel(
                        $"promotion-storage-{storageError}",
                        LogLevel.Error,
                        LogLevel.Debug),
                    "Promotion of clean-scanned file {FileRecordId} was deferred because storage cannot be used ({ExceptionType}, error {ErrorCode}). Quarantine={QuarantineStatus}, Clean={CleanStatus}. CorrelationId={CorrelationId}",
                    record.Id,
                    exception.GetType().Name,
                    storageError ?? exception.HResult,
                    quarantine,
                    clean,
                    record.CorrelationId);
                return FinalizationOutcome.PromotionUnreadable;
            }

            // A retry scans the quarantined file again, so it needs one that is not known to be
            // missing. Without it, only confirmed absence in both areas means missing.
            bool quarantineAbsent = IsAbsent(storagePaths.GetQuarantinePath, record.StorageName);
            attempt.FailureCode =
                quarantineAbsent && IsAbsent(storagePaths.GetCleanPath, record.StorageName)
                    ? ScanFailureCode.FileMissing
                    : ScanFailureCode.StorageError;
            attempt.IsRetryable = !quarantineAbsent;
            ApplyFailure(record, attempt, now);
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Clean-file promotion failed for file record {FileRecordId} ({ExceptionType}, error {ErrorCode}). Quarantine={QuarantineStatus}, Clean={CleanStatus}",
                record.Id,
                exception.GetType().Name,
                exception.HResult,
                quarantine,
                clean);
        }
        finally
        {
            if (leavesSecondCopy)
            {
                capacityGuard.Uncharged.Add(record.SizeBytes);
            }

            if (copy is not null)
            {
                await copy.DisposeAsync();
            }

            reservation?.Dispose();
        }

        return FinalizationOutcome.Finalized;
    }

    // For a result Clean that must not count. The original is locked if it is not null. Never ends with Clean.
    private FinalizationOutcome EndUntrustedScan(
        FileRecord record,
        ScanAttempt attempt,
        DateTimeOffset now,
        FileStream? original,
        StoredFileStatus? quarantine)
    {
        if (original is not null)
        {
            _deferral = null;
            UndoAttempt(record, attempt, ScanFailureCode.ScannerUnavailable, now);
            return FinalizationOutcome.ScanRepeated;
        }

        if (quarantine != StoredFileStatus.Missing
            || !AreAreasAvailable()
            || !IsAbsent(storagePaths.GetQuarantinePath, record.StorageName))
        {
            return DeferUnreadablePromotion(record, attempt, now, quarantine, clean: null);
        }

        // An interrupted promotion has already removed the original. Only files in quarantine are scanned, so the owner
        // has to upload this one again.
        attempt.FailureCode = IsAbsent(storagePaths.GetCleanPath, record.StorageName)
            ? ScanFailureCode.FileMissing
            : ScanFailureCode.ScannerUnavailable;
        attempt.IsRetryable = false;
        ApplyFailure(record, attempt, now);
        logger.LogError(
            "File {FileRecordId} ends as ScanFailed. ClamAV failed its self-test after the scan, and the file cannot be scanned again because it is no longer in quarantine. CorrelationId={CorrelationId}",
            record.Id,
            record.CorrelationId);
        return FinalizationOutcome.Finalized;
    }

    // An older version can have accepted a waiting DOCX with weaker rules. The check belongs here and not to the scan,
    // because the scan can have finished before the upgrade.
    private async Task<bool> IsStillAcceptedAsync(FileStream content, CancellationToken cancellationToken) =>
        await formatValidator.ValidateAsync(content, cancellationToken)
            is not { IsZipContainer: true, IsStructurallyValid: false };

    // Every byte stays where it is, like after other failed scans.
    private void RejectDocument(FileRecord record, ScanAttempt attempt, DateTimeOffset now)
    {
        attempt.Result = ScanAttemptResult.Failed;
        attempt.FailureCode = ScanFailureCode.ScannerSizeLimit;
        attempt.IsRetryable = false;
        ApplyFailure(record, attempt, now);
    }

    // True for errors that carry an errno. The promotion's own findings, such as other content under
    // a name, have none.
    private static bool IsOperatingSystemError(Exception exception) =>
        exception is UnauthorizedAccessException or IOException { HResult: > 0 };

    private FinalizationOutcome DeferUnreadablePromotion(
        FileRecord record,
        ScanAttempt attempt,
        DateTimeOffset now,
        StoredFileStatus? quarantine,
        StoredFileStatus? clean)
    {
        DeferPromotion(record, attempt, now, PromotionDeferral.Unreadable);
        logger.Log(
            capacityGuard.WarningFilter.GetLevel(
                "promotion-unreadable",
                LogLevel.Error,
                LogLevel.Debug),
            "Promotion of clean-scanned file {FileRecordId} was deferred because stored content could not be read. Quarantine={QuarantineStatus}, Clean={CleanStatus}. CorrelationId={CorrelationId}",
            record.Id,
            quarantine,
            clean,
            record.CorrelationId);
        return FinalizationOutcome.PromotionUnreadable;
    }

    // Returns false if another process has the file open with a lock, or if the filesystem has no
    // working file locks. Nothing is changed without the lock, so the promotion waits in both cases.
    private bool TryLockOriginal(FileRecord record, FileStream original)
    {
        int error = _disk.TryLock(original.SafeFileHandle);
        if (error == StorageDisk.LockIsHeld)
        {
            logger.Log(
                capacityGuard.WarningFilter.GetLevel(
                    "promotion-locked",
                    LogLevel.Warning,
                    LogLevel.Debug),
                "Promotion of clean-scanned file {FileRecordId} was deferred because the quarantined file is in use by another worker or process. CorrelationId={CorrelationId}",
                record.Id,
                record.CorrelationId);
        }
        else if (error != 0)
        {
            logger.Log(
                capacityGuard.WarningFilter.GetLevel(
                    "promotion-lock-failed",
                    LogLevel.Error,
                    LogLevel.Debug),
                "Promotion of clean-scanned file {FileRecordId} was deferred because the quarantined file could not be locked (error {ErrorCode}). Storage must support file locks. CorrelationId={CorrelationId}",
                record.Id,
                error,
                record.CorrelationId);
        }

        return error == 0;
    }

    // Decides whether the file in clean storage is the uploaded one: opened like every stored
    // file, and with the recorded SHA-256. If this attempt made a copy, it must be that copy, because
    // another one may have failed to be flushed. A file that opens but differs is reported as Unsafe.
    // An available file is also on disk, with its name, so the original is no longer needed. It is
    // returned open; for every other status the file is null. Throws a StorageFlushException if the
    // file or its name may not be on disk.
    private async Task<(StoredFileStatus Status, FileStream? File)> OpenVerifiedCleanFileAsync(
        FileRecord record,
        string cleanPath,
        FileStream? copy,
        CancellationToken cancellationToken)
    {
        StoredFileStatus status = StoredFileOpener.TryOpenRead(
            cleanPath,
            record.SizeBytes,
            bufferSize: 0,
            out FileStream? opened);
        if (opened is null)
        {
            return (status, null);
        }

        FileStream? content = opened;
        try
        {
            if ((OperatingSystem.IsLinux()
                    && copy is not null
                    && !StoredFilePromotion.AreSameFile(content.SafeFileHandle, copy.SafeFileHandle))
                || !await StoredFilePromotion.HasContentAsync(content, record.Sha256, cancellationToken))
            {
                return (StoredFileStatus.Unsafe, null);
            }

            if (OperatingSystem.IsLinux())
            {
                // Costs nothing for the copy, which was flushed before it got its name.
                _disk.Flush(content.SafeFileHandle);
                StoredFilePromotion.FlushDirectory(storagePaths.CleanRootPath, _disk);
            }

            FileStream verified = content;
            content = null;
            return (StoredFileStatus.Available, verified);
        }
        catch (Exception exception) when (
            exception is (IOException and not StorageFlushException) or UnauthorizedAccessException)
        {
            return (StoredFileStatus.Unreadable, null);
        }
        finally
        {
            if (content is not null)
            {
                await content.DisposeAsync();
            }
        }
    }

    // Removes what an interrupted promotion left under the temporary name, so that a new copy can be
    // made. Only after the original proved to be complete, and never anything that could be other
    // content: that makes the promotion fail with every file kept. What has the final name stays
    // until the new copy replaces it.
    private async Task RemoveInterruptedCopyAsync(
        FileRecord record,
        FileStream original,
        string temporaryPath,
        string cleanPath,
        CancellationToken cancellationToken)
    {
        if (StorageInspector.Probe(temporaryPath).Status == StorageProbeStatus.Absent)
        {
            return;
        }

        if (!await StoredFilePromotion.HasContentAsync(original, record.Sha256, cancellationToken))
        {
            throw new IOException("The quarantined file is not the file that was uploaded.");
        }

        if (!await StoredFilePromotion.TryRemoveTemporaryCopyAsync(
            temporaryPath, cleanPath, original, cancellationToken))
        {
            throw new IOException("The temporary name of a promotion holds other content.");
        }

        logger.LogInformation(
            "An incomplete copy left by an interrupted promotion of file {FileRecordId} was removed. CorrelationId={CorrelationId}",
            record.Id,
            record.CorrelationId);
    }

    // Normally no temporary copy is left at this point. One that an earlier attempt could not remove
    // is tried again here. If that fails too, storage maintenance reports it.
    private async Task TryRemoveUnneededTemporaryCopyAsync(
        FileRecord record,
        string temporaryPath,
        string cleanPath,
        FileStream verified,
        CancellationToken cancellationToken)
    {
        if (StorageInspector.Probe(temporaryPath).Status == StorageProbeStatus.Absent)
        {
            return;
        }

        try
        {
            if (!await StoredFilePromotion.TryRemoveTemporaryCopyAsync(
                temporaryPath, cleanPath, verified, cancellationToken))
            {
                logger.LogWarning(
                    "The temporary name of a promotion holds other content for file record {FileRecordId}. It was kept.",
                    record.Id);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "An unneeded copy could not be removed for file record {FileRecordId} ({ExceptionType}).",
                record.Id,
                exception.GetType().Name);
        }
    }

    // Returns the open copy, which now has the final name in clean storage. It is null if there is
    // other content. HasSpace is false when the copy ran out of space. The original is unchanged in
    // every case. Other failures throw.
    private async Task<(bool HasSpace, FileStream? Copy)> TryCopyAsync(
        FileRecord record,
        FileStream original,
        string quarantinePath,
        string temporaryPath,
        string cleanPath,
        CancellationToken cancellationToken)
    {
        try
        {
            return (true, await StoredFilePromotion.TryCopyAsync(
                original,
                quarantinePath,
                temporaryPath,
                cleanPath,
                record.SizeBytes,
                record.Sha256,
                _disk,
                promotionObserver,
                cancellationToken));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            if (StorageInspector.Probe(temporaryPath).Status != StorageProbeStatus.Absent)
            {
                logger.LogError(
                    "An incomplete copy could not be removed for file record {FileRecordId}.",
                    record.Id);
                capacityGuard.Uncharged.Add(record.SizeBytes);
            }

            if (StorageErrors.IsOutOfSpace(exception))
            {
                return (false, null);
            }

            throw;
        }
    }

    // Returns false when the original could not be removed. The complete file is in clean storage
    // by then, so this is no reason to fail the scan; the next attempt continues from there. Throws
    // when quarantine now holds another file, which is kept.
    private bool TryRemoveOriginal(FileRecord record, FileStream original, string quarantinePath)
    {
        bool removed;
        try
        {
            removed = StoredFilePromotion.TryRemove(
                quarantinePath,
                original.SafeFileHandle,
                record.SizeBytes);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.Log(
                capacityGuard.WarningFilter.GetLevel(
                    "promotion-original",
                    LogLevel.Error,
                    LogLevel.Debug),
                "Promotion of clean-scanned file {FileRecordId} was deferred because the quarantined original could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                record.Id,
                exception.GetType().Name,
                record.CorrelationId);
            return false;
        }

        if (!removed)
        {
            throw new IOException("The quarantined file was replaced during its promotion.");
        }

        try
        {
            StoredFilePromotion.FlushDirectory(storagePaths.QuarantineRootPath, _disk);
        }
        catch (IOException exception)
        {
            // At worst a power loss brings the original back next to the clean file, where storage
            // maintenance reports it as a duplicate.
            logger.LogWarning(
                "The removal of a promoted original could not be flushed to disk for file record {FileRecordId} ({ExceptionType}).",
                record.Id,
                exception.GetType().Name);
        }

        return true;
    }

    // The clean result is already stored with the completed attempt, so the record stays in
    // Scanning with its bytes where they are and charged, and recovery retries the promotion
    // when it is due, also after a restart. Neither a shortage of space nor storage or stored
    // content that cannot be used for now is a scan failure: it uses up no scan attempt and can
    // never become a terminal ScanFailed.
    private void DeferPromotion(
        FileRecord record,
        ScanAttempt attempt,
        DateTimeOffset now,
        PromotionDeferral? reason)
    {
        _deferral = reason;
        // Doubles the time since the scan completed, within the configured retry delays.
        ScannerWorkerOptions configuredOptions = options.Value;
        double delaySeconds = Math.Clamp(
            (now - (attempt.CompletedAtUtc ?? now)).TotalSeconds,
            configuredOptions.InitialRetryDelaySeconds,
            configuredOptions.MaximumRetryDelaySeconds);
        record.NextScanAttemptAtUtc = now.AddSeconds(delaySeconds);
    }

    // The errno of StoredFilePromotion.GetStorageError. It is null if an area cannot be used.
    private static PromotionDeferral GetDeferral(int? storageError) => storageError switch
    {
        // ENOSPC and EDQUOT
        28 or 122 => PromotionDeferral.LowSpace,
        // EPERM, EACCES, and EROFS
        1 or 13 or 30 => PromotionDeferral.NotWritable,
        // Also EIO, which does not say whether reading or writing failed.
        _ => PromotionDeferral.Unreadable
    };

    private async Task FinalizeInfectedAsync(
        FileRecord record,
        ScanAttempt attempt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        bool deletionSucceeded = await TryDeleteStoredBytesAsync(record, cancellationToken);
        record.Status = FileRecordStatus.Infected;
        record.StorageState = deletionSucceeded
            ? FileStorageState.Deleted
            : FileStorageState.Quarantine;
        record.ScanCompletedAtUtc = now;
        record.UpdatedAtUtc = now;
        record.DetectionName = attempt.DetectionName;
        record.LastScanFailureCode = deletionSucceeded
            ? null
            : ScanFailureCode.StorageError;
        if (!deletionSucceeded)
        {
            attempt.FailureCode = ScanFailureCode.StorageError;
        }

        attempt.IsRetryable = false;
        ClearActiveClaim(record);
        auditWriter.Add(
            AuditEventType.MalwareDetected,
            GetOrCreateCorrelationId(record),
            fileRecordId: record.Id,
            previousStatus: FileRecordStatus.Scanning,
            newStatus: FileRecordStatus.Infected,
            durationMilliseconds: GetDurationMilliseconds(attempt));
    }

    private async Task<int> CleanupInfectedFilesAsync(CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        List<Guid> candidateIds = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.Status == FileRecordStatus.Infected
                && record.StorageState != FileStorageState.Deleted)
            .OrderBy(record => record.ScanCompletedAtUtc)
            .Select(record => record.Id)
            .Take(RecoveryBatchSize)
            .ToListAsync(cancellationToken);
        int cleaned = 0;

        foreach (Guid fileRecordId in candidateIds)
        {
            dbContext.ChangeTracker.Clear();
            await using IDbContextTransaction transaction =
                await dbContext.Database.BeginTransactionAsync(cancellationToken);
            FileRecord? record = await LockFileAsync(fileRecordId, cancellationToken);
            if (record is null
                || record.Status != FileRecordStatus.Infected
                || record.StorageState == FileStorageState.Deleted)
            {
                continue;
            }

            if (await TryDeleteStoredBytesAsync(record, cancellationToken))
            {
                record.StorageState = FileStorageState.Deleted;
                record.LastScanFailureCode = null;
                record.UpdatedAtUtc = timeProvider.GetUtcNow();
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(CancellationToken.None);
                cleaned++;
            }
        }

        return cleaned;
    }

    private async Task<int> RequeueDueFailuresAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        int maximumAttempts = options.Value.MaximumAttempts;
        dbContext.ChangeTracker.Clear();
        // After MaximumAttempts was lowered, files can have a planned attempt that they may not use
        // anymore. They lose it at once and are finally failed, like every file without attempts left.
        return await dbContext.FileRecords
            .Where(record => record.Status == FileRecordStatus.ScanFailed
                && record.NextScanAttemptAtUtc != null
                && (record.NextScanAttemptAtUtc <= now || record.ScanAttemptCount >= maximumAttempts))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(
                    record => record.Status,
                    record => record.ScanAttemptCount < maximumAttempts
                        ? FileRecordStatus.PendingScan
                        : FileRecordStatus.ScanFailed)
                .SetProperty(record => record.NextScanAttemptAtUtc, (DateTimeOffset?)null)
                .SetProperty(record => record.UpdatedAtUtc, now),
                cancellationToken);
    }

    private void ApplyFailure(
        FileRecord record,
        ScanAttempt attempt,
        DateTimeOffset now)
    {
        record.Status = FileRecordStatus.ScanFailed;
        record.ScanCompletedAtUtc = now;
        record.UpdatedAtUtc = now;
        record.DetectionName = null;
        record.LastScanFailureCode = attempt.FailureCode ?? ScanFailureCode.Unknown;
        record.NextScanAttemptAtUtc = attempt.IsRetryable
            && record.ScanAttemptCount < options.Value.MaximumAttempts
                ? now + CalculateBackoff(record.ScanAttemptCount)
                : null;
        ClearActiveClaim(record);
        auditWriter.Add(
            AuditEventType.ScanFailed,
            GetOrCreateCorrelationId(record),
            fileRecordId: record.Id,
            previousStatus: FileRecordStatus.Scanning,
            newStatus: FileRecordStatus.ScanFailed,
            failureCode: record.LastScanFailureCode,
            durationMilliseconds: GetDurationMilliseconds(attempt));
    }

    private TimeSpan CalculateBackoff(int completedAttemptCount)
    {
        ScannerWorkerOptions configuredOptions = options.Value;
        long multiplier = 1L << Math.Min(Math.Max(completedAttemptCount - 1, 0), 30);
        long seconds = Math.Min(
            configuredOptions.MaximumRetryDelaySeconds,
            configuredOptions.InitialRetryDelaySeconds * multiplier);
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task<bool> TryDeleteStoredBytesAsync(FileRecord record, CancellationToken cancellationToken)
    {
        // In other storage the bytes look deleted although they still exist. So the check is repeated before
        // the record says that they are gone.
        if (!await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken))
        {
            return false;
        }

        try
        {
            StoredFileRemover.DeleteAndConfirmAbsent(
                storagePaths.GetQuarantinePath(record.StorageName),
                storagePaths.GetPromotionPath(record.StorageName),
                storagePaths.GetCleanPath(record.StorageName));
            return storageIdentity.IsVerified();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Infected-byte deletion failed for file record {FileRecordId} ({ExceptionType}).",
                record.Id,
                exception.GetType().Name);
            return false;
        }
    }

    // Before a file counts as missing: the record can be from a database that was replaced.
    public Task<bool> IsStorageVerifiedAsync(CancellationToken cancellationToken) =>
        storageIdentity.IsVerifiedAsync(dbContext, cancellationToken);

    // An area that is missing or cannot be searched makes every file in it look unreadable, without an
    // error code. In a usable one, a name that was never given to a file is confirmed to be absent.
    private bool AreAreasAvailable()
    {
        string unusedName = storagePaths.CreateStorageName(Guid.NewGuid());
        return IsAbsent(storagePaths.GetQuarantinePath, unusedName)
            && IsAbsent(storagePaths.GetCleanPath, unusedName);
    }

    // True only for confirmed absence; an error never looks like a missing file.
    private static bool IsAbsent(Func<string, string> getPath, string storageName)
    {
        try
        {
            return StorageInspector.Probe(getPath(storageName)).Status == StorageProbeStatus.Absent;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<FileRecord?> LockFileAsync(
        Guid fileRecordId,
        CancellationToken cancellationToken)
    {
        // Each file is progress, because a batch of the recovery can take long.
        health?.Scanner.Beat();
        return await dbContext.FileRecords
            .FromSqlInterpolated($$"""
                SELECT f.*
                FROM "FileRecords" AS f
                WHERE f."Id" = {{fileRecordId}}
                FOR UPDATE SKIP LOCKED
                """)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static void ClearActiveClaim(FileRecord record)
    {
        record.ActiveScanAttemptId = null;
        record.ScanningStartedAtUtc = null;
    }

    private static string GetOrCreateCorrelationId(FileRecord record)
    {
        record.CorrelationId ??= CorrelationIdPolicy.Create();
        return record.CorrelationId;
    }

    private static long GetDurationMilliseconds(ScanAttempt attempt)
    {
        DateTimeOffset completedAtUtc = attempt.CompletedAtUtc ?? attempt.StartedAtUtc;
        return Math.Max(0, (long)(completedAtUtc - attempt.StartedAtUtc).TotalMilliseconds);
    }

    private static string? BoundMetadata(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : new string(value
                .Select(character => char.IsControl(character) ? '_' : character)
                .Take(256)
                .ToArray());
    }

    private enum FinalizationOutcome
    {
        // Another worker holds the record, or it no longer waits for this step.
        NotFinalized,
        Finalized,

        // Clean storage lacks space, or ClamAV has not passed its self-test.
        PromotionDeferred,

        // ClamAV failed its self-test after the scan, so the file waits for a new one.
        ScanRepeated,

        // Storage or stored content could not be used: read, written, locked, flushed, or removed. The
        // next files are still tried, because the cause can be this one.
        PromotionUnreadable
    }
}
