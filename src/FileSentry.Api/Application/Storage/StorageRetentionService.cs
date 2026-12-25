using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Application.Storage;

// Expired temp files, terminal failed scans, and purging of deleted records. Every change
// requires Enforce mode; in ReportOnly mode the same checks only count what would happen.
public sealed class StorageRetentionService(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    ActiveUploadRegistry activeUploads,
    AuditEventWriter auditWriter,
    ILogger<StorageRetentionService> logger)
{
    private const int RetentionPageSize = 500;

    // Bounds the memory and the attempts of the temp pass. It is much higher than the default
    // MaximumActionsPerPass and never lower, so files that cannot be removed do not use up the
    // limit for removals.
    internal const int MaximumTempAttemptsPerPass = StorageMaintenanceOptions.MaximumActionsPerPassLimit;

    private static readonly string ScanFailedStatus = FileRecordStatus.ScanFailed.ToString();
    private static readonly string DeletedStatus = FileRecordStatus.Deleted.ToString();
    private static readonly string DeletedState = FileStorageState.Deleted.ToString();
    private static readonly string InfectedResult = ScanAttemptResult.Infected.ToString();

    // The last temp file of a pass that used all its attempts and left files unchecked. The next
    // pass starts behind it. It only decides the order: losing it at a restart is harmless, and
    // every file is checked again before its removal. This service is created for each run, so
    // the position belongs to the storage, which exists once per host.
    private static readonly ConditionalWeakTable<StoragePathProvider, StorageEntry> s_tempResumeAfter = [];

    private static int s_fileLockingWarningLogged;

    // Temp files are never charged or audited. A temp file may be removed only when it has a
    // generated name, is a regular file, is not registered by an upload in this process, is
    // old enough, and an exclusive open succeeds (no other process holds an upload lease).
    internal Task CleanTempAsync(StorageMaintenanceRun run, CancellationToken cancellationToken)
    {
        long unexpectedEntries = 0;
        _ = s_tempResumeAfter.TryGetValue(storagePaths, out StorageEntry? resumeAfter);
        TempSelection selection;
        try
        {
            selection = StorageCandidateSelector.SelectExpiredTemp(
                StorageInspector.EnumerateEntries(storagePaths.TempRootPath),
                activeUploads.IsActive,
                run.StartedAtUtc,
                run.MinimumAge,
                MaximumTempAttemptsPerPass,
                resumeAfter,
                finding =>
                {
                    if (finding == StorageFinding.UnexpectedEntry)
                    {
                        unexpectedEntries++;
                        run.Count(finding);
                    }
                    else
                    {
                        run.DetectObject(finding, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                    }
                },
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            run.MarkAreaUnverifiable(StorageArea.Temp);
            run.Count(StorageFinding.UnverifiableRoot);
            logger.LogError(
                "Storage area {StorageArea} could not be verified ({ExceptionType}); dependent checks were skipped. CorrelationId={CorrelationId}",
                StorageArea.Temp,
                exception.GetType().Name,
                run.CorrelationId);
            return Task.CompletedTask;
        }

        if (unexpectedEntries > 0)
        {
            logger.LogWarning(
                "Storage area {StorageArea} contains {Count} unexpected entries; they were left in place. CorrelationId={CorrelationId}",
                StorageArea.Temp,
                unexpectedEntries,
                run.CorrelationId);
        }

        run.Count(StorageFinding.ExpiredTempFile, selection.ExpiredCount);
        if (selection.OldestCandidates.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (StorageInspector.IsFileLockingDisabled())
        {
            // Without advisory file locking an exclusive open proves nothing about other
            // processes, so temp retention runs report-only (fail closed).
            run.Count(StorageFinding.UnverifiableEntry, selection.OldestCandidates.Count);
            run.MarkIncomplete();
            if (Interlocked.Exchange(ref s_fileLockingWarningLogged, 1) == 0)
            {
                logger.LogWarning(
                    "Temp file retention is report-only because .NET file locking is disabled. CorrelationId={CorrelationId}",
                    run.CorrelationId);
            }

            return Task.CompletedTask;
        }

        // The enumeration has completed; only the bounded candidate list is acted on.
        // MaximumActionsPerPass bounds removals (or eligible files in ReportOnly), so files that
        // are locked or cannot be removed do not starve newer ones.
        int attempted = 0;
        int counted = 0;
        foreach (StorageEntry candidate in selection.OldestCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempted++;
            if (ProcessTempCandidate(run, candidate) && ++counted >= run.MaximumActionsPerPass)
            {
                break;
            }
        }

        if (selection.ExpiredCount > attempted)
        {
            run.MarkIncomplete();
            logger.LogInformation(
                "Storage maintenance pass {StorageArea} found {CandidateCount} expired temp files; {AttemptedCount} were checked in this run, and the others wait for a later run. CorrelationId={CorrelationId}",
                StorageArea.Temp,
                selection.ExpiredCount,
                attempted,
                run.CorrelationId);
        }

        // A pass that reached the limit for removals made progress, so the next one starts with
        // the oldest files again.
        if (selection.ExpiredCount > attempted && counted < run.MaximumActionsPerPass)
        {
            s_tempResumeAfter.AddOrUpdate(storagePaths, selection.OldestCandidates[^1]);
        }
        else
        {
            s_tempResumeAfter.Remove(storagePaths);
        }

        return Task.CompletedTask;
    }

    // Terminal failed scans (no retry scheduled) older than the retention period are deleted.
    // Quota is released only for bytes this run positively observed and removed itself, under
    // roots verified immediately before and after the removal; anything else stays charged.
    internal async Task ApplyFailedScanRetentionAsync(
        StorageMaintenanceRun run,
        CancellationToken cancellationToken)
    {
        if (run.ScanFailedRetentionDays == 0)
        {
            return;
        }

        DateTimeOffset cutoff = run.StartedAtUtc.AddDays(-run.ScanFailedRetentionDays);

        // Keyset pages in (ScanCompletedAtUtc, Id) order, oldest first. MaximumActionsPerPass
        // bounds removals (or eligible records in ReportOnly), not inspections, so records that
        // can never be processed (missing, mismatched, unverifiable, or locked) cannot starve
        // newer ones. Memory stays bounded by the page size.
        DateTimeOffset lastCompletedAt = DateTimeOffset.MinValue;
        Guid lastId = Guid.Empty;
        long counted = 0;
        while (counted < run.MaximumActionsPerPass)
        {
            cancellationToken.ThrowIfCancellationRequested();
            dbContext.ChangeTracker.Clear();
            List<RetentionCandidate> page = await dbContext.FileRecords
                .FromSqlInterpolated($"""
                    SELECT f.*
                    FROM "FileRecords" AS f
                    WHERE f."Status" = {ScanFailedStatus}
                      AND f."NextScanAttemptAtUtc" IS NULL
                      AND f."StorageState" <> {DeletedState}
                      AND f."ScanCompletedAtUtc" <= {cutoff}
                      AND (f."ScanCompletedAtUtc", f."Id") > ({lastCompletedAt}, {lastId})
                    ORDER BY f."ScanCompletedAtUtc", f."Id"
                    LIMIT {RetentionPageSize}
                    """)
                .AsNoTracking()
                .Select(record => new RetentionCandidate(record.Id, record.ScanCompletedAtUtc!.Value))
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                return;
            }

            foreach (RetentionCandidate candidate in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!run.QuarantineRootVerified || !run.CleanRootVerified)
                {
                    // A root failed re-verification earlier in this pass.
                    return;
                }

                if (await ApplyFailedScanRetentionAsync(run, candidate.Id, cutoff, cancellationToken)
                    && ++counted >= run.MaximumActionsPerPass)
                {
                    // Newer records may follow.
                    run.MarkIncomplete();
                    return;
                }
            }

            // The cursor must strictly advance in PostgreSQL's (timestamptz, uuid) order.
            // Anomalous timestamps that do not round-trip (a finite 0001-01-01 and -infinity
            // both read back as DateTimeOffset.MinValue, which is written as -infinity) could
            // otherwise repeat a page or alternate between pages forever.
            if (!IsAfter(page[^1], lastCompletedAt, lastId))
            {
                run.MarkIncomplete();
                logger.LogWarning(
                    "Failed-scan retention stopped because its keyset cursor did not advance. CorrelationId={CorrelationId}",
                    run.CorrelationId);
                return;
            }

            lastCompletedAt = page[^1].ScanCompletedAtUtc;
            lastId = page[^1].Id;
            if (page.Count < RetentionPageSize)
            {
                return;
            }
        }
    }

    private static bool IsAfter(RetentionCandidate candidate, DateTimeOffset completedAt, Guid id)
    {
        int byTime = candidate.ScanCompletedAtUtc.CompareTo(completedAt);
        if (byTime != 0)
        {
            return byTime > 0;
        }

        // PostgreSQL orders uuid values by their RFC 4122 (big-endian) bytes.
        Span<byte> candidateBytes = stackalloc byte[16];
        Span<byte> idBytes = stackalloc byte[16];
        candidate.Id.TryWriteBytes(candidateBytes, bigEndian: true, out _);
        id.TryWriteBytes(idBytes, bigEndian: true, out _);
        return candidateBytes.SequenceCompareTo(idBytes) > 0;
    }

    // Purges records that were deleted before the retention period. Audit events are never
    // deleted, and records with an infected scan attempt are kept because they hold the
    // detection evidence.
    internal async Task PurgeDeletedRecordsAsync(
        StorageMaintenanceRun run,
        CancellationToken cancellationToken)
    {
        if (run.DeletedRecordRetentionDays == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset cutoff = run.StartedAtUtc.AddDays(-run.DeletedRecordRetentionDays);
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);
        List<FileRecord> expired = await dbContext.FileRecords
            .FromSqlInterpolated($"""
                SELECT f.*
                FROM "FileRecords" AS f
                WHERE f."Status" = {DeletedStatus}
                  AND f."StorageState" = {DeletedState}
                  AND f."UpdatedAtUtc" <= {cutoff}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM "ScanAttempts" AS a
                      WHERE a."FileRecordId" = f."Id"
                        AND a."Result" = {InfectedResult})
                ORDER BY f."UpdatedAtUtc", f."Id"
                LIMIT {run.MaximumActionsPerPass}
                FOR UPDATE OF f SKIP LOCKED
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (expired.Count == 0)
        {
            return;
        }

        if (expired.Count == run.MaximumActionsPerPass)
        {
            // Newer records may follow.
            run.MarkIncomplete();
        }

        Guid[] ids = [.. expired.Select(record => record.Id)];
        foreach (Guid id in ids)
        {
            run.DetectRecord(
                StorageFinding.ExpiredDeletedRecord,
                id,
                run.Enforce ? StorageMaintenanceRun.ActionPurge : StorageMaintenanceRun.ActionReportOnly);
        }

        if (!run.Enforce)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return;
        }

        // Scan attempts are removed by the database-level cascade.
        await dbContext.FileRecords
            .Where(record => ids.Contains(record.Id))
            .ExecuteDeleteAsync(cancellationToken);
        foreach (Guid id in ids)
        {
            auditWriter.Add(
                AuditEventType.DeletedRecordPurged,
                run.CorrelationId,
                fileRecordId: id,
                previousStatus: FileRecordStatus.Deleted);
        }

        await dbContext.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        foreach (Guid _ in ids)
        {
            run.Resolve(StorageFinding.ExpiredDeletedRecord);
        }
    }

    // Returns true when the file counts against MaximumActionsPerPass: it was removed, may have
    // been removed (Enforce), or was found eligible (ReportOnly).
    private bool ProcessTempCandidate(StorageMaintenanceRun run, StorageEntry candidate)
    {
        if (activeUploads.IsActive(candidate.Name))
        {
            run.DetectObject(StorageFinding.InFlightEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            return false;
        }

        string path;
        try
        {
            path = storagePaths.GetTempPath(candidate.Name);
        }
        catch (InvalidOperationException)
        {
            run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            return false;
        }

        if (!IsStillExpired(run, path, out StorageFinding reclassified))
        {
            if (reclassified != StorageFinding.Consistent)
            {
                run.DetectObject(reclassified, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            }

            return false;
        }

        ExclusiveOpenResult openResult = StorageInspector.TryOpenExclusive(
            path,
            out SafeFileHandle? exclusiveHandle);
        switch (openResult)
        {
            case ExclusiveOpenResult.Absent:
                return false;
            case ExclusiveOpenResult.InUse:
                run.DetectObject(StorageFinding.InFlightEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                return false;
            case ExclusiveOpenResult.Unverifiable:
                run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                return false;
        }

        // Delete while still holding the exclusive handle, so no upload can take a lease on
        // the file between the check and the removal.
        using (exclusiveHandle)
        {
            if (!IsStillExpired(run, path, out reclassified))
            {
                if (reclassified != StorageFinding.Consistent)
                {
                    run.DetectObject(reclassified, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                }

                return false;
            }

            if (!run.Enforce)
            {
                return true;
            }

            try
            {
                StoredFileRemover.DeleteAndConfirmAbsent(path);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                if (run.ShouldLogFailure())
                {
                    logger.LogError(
                        "An expired temp file could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                        exception.GetType().Name,
                        run.CorrelationId);
                }

                // Only a file that is still there was certainly not removed.
                return StorageInspector.Probe(path).Status != StorageProbeStatus.Present;
            }
        }

        run.Resolve(StorageFinding.ExpiredTempFile);
        return true;
    }

    // Re-checks a temp candidate without following links. reclassified is Consistent when the
    // file is simply gone.
    private static bool IsStillExpired(
        StorageMaintenanceRun run,
        string path,
        out StorageFinding reclassified)
    {
        StorageProbe probe = StorageInspector.Probe(path);
        if (probe.Status == StorageProbeStatus.Absent)
        {
            reclassified = StorageFinding.Consistent;
            return false;
        }

        if (probe.Status == StorageProbeStatus.Unverifiable)
        {
            reclassified = StorageFinding.UnverifiableEntry;
            return false;
        }

        reclassified = StorageReconciliationPolicy.DecideTempEntry(
            probe.LastWriteUtc,
            run.StartedAtUtc,
            run.MinimumAge);
        return reclassified == StorageFinding.ExpiredTempFile;
    }

    // Returns true when the record counts against MaximumActionsPerPass: it was removed
    // (Enforce) or found eligible (ReportOnly).
    private async Task<bool> ApplyFailedScanRetentionAsync(
        StorageMaintenanceRun run,
        Guid fileRecordId,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);
        FileRecord? record = await dbContext.FileRecords
            .FromSqlInterpolated($"""
                SELECT f.*
                FROM "FileRecords" AS f
                WHERE f."Id" = {fileRecordId}
                  AND f."Status" = {ScanFailedStatus}
                  AND f."NextScanAttemptAtUtc" IS NULL
                  AND f."StorageState" <> {DeletedState}
                  AND f."ScanCompletedAtUtc" <= {cutoff}
                FOR UPDATE SKIP LOCKED
                """)
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            run.DetectRecord(StorageFinding.RecordBusy, fileRecordId, StorageMaintenanceRun.ActionNone);
            return false;
        }

        if (!TryGetRetainedPaths(record, out string quarantinePath, out string cleanPath))
        {
            // Only the canonical generated name of this record identifies its bytes.
            run.DetectRecord(StorageFinding.UnverifiableEntry, record.Id, StorageMaintenanceRun.ActionKept);
            return false;
        }

        // The roots were verified when the run started, possibly long ago; a renamed, unmounted,
        // or replaced area must not be trusted now.
        if (!ReverifyRetainedRoots(run))
        {
            return false;
        }

        // The charge must not be released while a promotion's temporary copy holds the bytes too.
        // The entry pass, or the owner, removes it first.
        if (StorageInspector.Probe(storagePaths.GetPromotionPath(record.StorageName)).Status
            != StorageProbeStatus.Absent)
        {
            run.DetectRecord(
                StorageFinding.InterruptedPromotion,
                record.Id,
                StorageMaintenanceRun.ActionKept);
            return false;
        }

        StorageProbe quarantine = StorageInspector.Probe(quarantinePath);
        StorageProbe clean = StorageInspector.Probe(cleanPath);
        StorageFinding observed = StorageReconciliationPolicy.DecideRetainedBytes(
            record.StorageState,
            quarantine,
            clean,
            record.SizeBytes);
        if (observed != StorageFinding.ExpiredFailedScan)
        {
            // Missing, unverifiable, or mismatched bytes are never released: the record stays
            // charged and is only reported (an empty replacement volume reads as MissingBytes).
            run.DetectRecord(observed, record.Id, StorageMaintenanceRun.ActionKept);
            return false;
        }

        // Size alone does not identify the bytes: every present copy must also have the
        // recorded SHA-256, or a same-size foreign file could release the record's charge.
        StorageFinding content = await VerifyRecordedContentAsync(
            record,
            quarantinePath,
            quarantine,
            cleanPath,
            clean,
            cancellationToken);
        if (content != StorageFinding.ExpiredFailedScan)
        {
            run.DetectRecord(content, record.Id, StorageMaintenanceRun.ActionKept);
            return false;
        }

        run.DetectRecord(
            StorageFinding.ExpiredFailedScan,
            record.Id,
            run.Enforce ? StorageMaintenanceRun.ActionDelete : StorageMaintenanceRun.ActionReportOnly);
        if (!run.Enforce)
        {
            return true;
        }

        // The state change is written first under the row lock but committed only after the
        // removal is confirmed. A database failure here leaves the bytes untouched; a crash
        // after the removal and before the commit leaves the record charged with MissingBytes,
        // which is the fail-safe direction and needs operator or owner action.
        ScanFailureCode? failureCode = record.LastScanFailureCode;
        // Captured before the state change: it decides which copy is the record's own.
        FileStorageState retainedState = record.StorageState;
        record.Status = FileRecordStatus.Deleted;
        record.StorageState = FileStorageState.Deleted;
        record.NextScanAttemptAtUtc = null;
        record.ActiveScanAttemptId = null;
        record.ScanningStartedAtUtc = null;
        record.UpdatedAtUtc = run.StartedAtUtc;
        auditWriter.Add(
            AuditEventType.FailedScanRetentionDeleted,
            run.CorrelationId,
            fileRecordId: record.Id,
            previousStatus: FileRecordStatus.ScanFailed,
            newStatus: FileRecordStatus.Deleted,
            failureCode: failureCode);
        await dbContext.SaveChangesAsync(cancellationToken);

        RemovalOutcome removal = RemoveObservedBytes(
            run,
            record.Id,
            retainedState,
            quarantinePath,
            cleanPath,
            quarantine,
            clean);
        if (removal != RemovalOutcome.Removed)
        {
            // Disposing the transaction rolls the state change back; the record stays charged.
            // An attempted removal counts against the action limit even when it failed part
            // way, so one pass can never change more than MaximumActionsPerPass records' bytes.
            return removal == RemovalOutcome.Attempted;
        }

        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The commit outcome is unknown: the record is either deleted or still charged with
            // MissingBytes; the next run reads which.
            logger.LogCritical(
                "Committing the deletion of expired failed scan {FileRecordId} failed after its stored bytes were removed ({ExceptionType}); the outcome is unknown. CorrelationId={CorrelationId}",
                record.Id,
                exception.GetType().Name,
                run.CorrelationId);
            throw;
        }

        run.Resolve(StorageFinding.ExpiredFailedScan);
        return true;
    }

    // Removes exactly the copies observed for the record. Both roots are re-verified right
    // before the unlink, the copies must be unchanged since they were observed, and the roots
    // must still verify after the removal; otherwise nothing is released. The copy in the other
    // area is removed first, so a failure part way leaves the record's own copy in place.
    private RemovalOutcome RemoveObservedBytes(
        StorageMaintenanceRun run,
        Guid fileRecordId,
        FileStorageState state,
        string quarantinePath,
        string cleanPath,
        StorageProbe observedQuarantine,
        StorageProbe observedClean)
    {
        if (!ReverifyRetainedRoots(run))
        {
            return RemovalOutcome.NotAttempted;
        }

        if (StorageInspector.Probe(quarantinePath) != observedQuarantine
            || StorageInspector.Probe(cleanPath) != observedClean)
        {
            run.DetectRecord(StorageFinding.UnverifiableEntry, fileRecordId, StorageMaintenanceRun.ActionKept);
            return RemovalOutcome.NotAttempted;
        }

        (string expectedPath, string otherPath) = state == FileStorageState.Clean
            ? (cleanPath, quarantinePath)
            : (quarantinePath, cleanPath);
        try
        {
            StoredFileRemover.DeleteAndConfirmAbsent(otherPath, expectedPath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The bytes may still be retained, so the record stays charged.
            run.DetectRecord(StorageFinding.UnverifiableEntry, fileRecordId, StorageMaintenanceRun.ActionKept);
            if (run.ShouldLogFailure())
            {
                logger.LogError(
                    "Stored bytes of expired failed scan {FileRecordId} could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                    fileRecordId,
                    exception.GetType().Name,
                    run.CorrelationId);
            }

            return RemovalOutcome.Attempted;
        }

        if (!ReverifyRetainedRoots(run))
        {
            logger.LogError(
                "Storage roots changed while bytes of expired failed scan {FileRecordId} were removed; the record stays charged. CorrelationId={CorrelationId}",
                fileRecordId,
                run.CorrelationId);
            return RemovalOutcome.Attempted;
        }

        return RemovalOutcome.Removed;
    }

    // Returns ExpiredFailedScan when every present copy has the recorded SHA-256,
    // ContentMismatch when one differs, and UnverifiableEntry when one cannot be read.
    private static async Task<StorageFinding> VerifyRecordedContentAsync(
        FileRecord record,
        string quarantinePath,
        StorageProbe quarantine,
        string cleanPath,
        StorageProbe clean,
        CancellationToken cancellationToken)
    {
        foreach ((string path, StorageProbe probe) in new[] { (quarantinePath, quarantine), (cleanPath, clean) })
        {
            if (probe.Status != StorageProbeStatus.Present)
            {
                continue;
            }

            string? hash = await TryHashAsync(path, cancellationToken);
            if (hash is null)
            {
                return StorageFinding.UnverifiableEntry;
            }

            if (!string.Equals(hash, record.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return StorageFinding.ContentMismatch;
            }
        }

        return StorageFinding.ExpiredFailedScan;
    }

    // Hashes a stored copy. The open is read-write so that an entry swapped for a FIFO after
    // classification cannot block it, and non-seekable handles are rejected. Content is only
    // hashed, never logged or interpreted.
    private static async Task<string?> TryHashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            _ = RandomAccess.GetLength(handle);
            await using var stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0, isAsync: true);
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexString(hash);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private bool TryGetRetainedPaths(FileRecord record, out string quarantinePath, out string cleanPath)
    {
        quarantinePath = string.Empty;
        cleanPath = string.Empty;
        if (!StoragePathProvider.TryParseStorageName(record.StorageName, out Guid storageId)
            || storageId != record.Id)
        {
            return false;
        }

        try
        {
            quarantinePath = storagePaths.GetQuarantinePath(record.StorageName);
            cleanPath = storagePaths.GetCleanPath(record.StorageName);
            return true;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private bool ReverifyRetainedRoots(StorageMaintenanceRun run) =>
        ReverifyRoot(run, StorageArea.Quarantine, storagePaths.QuarantineRootPath)
        && ReverifyRoot(run, StorageArea.Clean, storagePaths.CleanRootPath);

    private bool ReverifyRoot(StorageMaintenanceRun run, StorageArea area, string path)
    {
        try
        {
            StorageInspector.VerifyRoot(path);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            run.MarkAreaUnverifiable(area);
            run.Count(StorageFinding.UnverifiableRoot);
            logger.LogError(
                "Storage area {StorageArea} could not be verified ({ExceptionType}); dependent checks were skipped. CorrelationId={CorrelationId}",
                area,
                exception.GetType().Name,
                run.CorrelationId);
            return false;
        }
    }

    private sealed record RetentionCandidate(Guid Id, DateTimeOffset ScanCompletedAtUtc);

    private enum RemovalOutcome
    {
        NotAttempted = 0,
        Attempted = 1,
        Removed = 2
    }
}
