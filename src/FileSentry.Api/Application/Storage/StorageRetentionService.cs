using System.Data;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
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
    private static readonly string ScanFailedStatus = FileRecordStatus.ScanFailed.ToString();
    private static readonly string DeletedStatus = FileRecordStatus.Deleted.ToString();
    private static readonly string DeletedState = FileStorageState.Deleted.ToString();
    private static readonly string InfectedResult = ScanAttemptResult.Infected.ToString();

    private static int s_fileLockingWarningLogged;

    // Temp files are never charged or audited. A temp file may be removed only when it has a
    // generated name, is a regular file, is not registered by an upload in this process, is
    // old enough, and an exclusive open succeeds (no other process holds an upload lease).
    internal Task CleanTempAsync(StorageMaintenanceRun run, CancellationToken cancellationToken)
    {
        long unexpectedEntries = 0;
        TempSelection selection;
        try
        {
            selection = StorageCandidateSelector.SelectExpiredTemp(
                StorageInspector.EnumerateEntries(storagePaths.TempRootPath),
                activeUploads.IsActive,
                run.StartedAtUtc,
                run.MinimumAge,
                run.MaximumActionsPerPass,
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
        if (selection.ExpiredCount > selection.OldestCandidates.Count)
        {
            logger.LogInformation(
                "Storage maintenance pass {StorageArea} found {CandidateCount} expired temp files; the oldest {Limit} are processed in this run. CorrelationId={CorrelationId}",
                StorageArea.Temp,
                selection.ExpiredCount,
                selection.OldestCandidates.Count,
                run.CorrelationId);
        }

        if (selection.OldestCandidates.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (StorageInspector.IsFileLockingDisabled())
        {
            // Without advisory file locking an exclusive open proves nothing about other
            // processes, so temp retention runs report-only (fail closed).
            run.Count(StorageFinding.UnverifiableEntry, selection.OldestCandidates.Count);
            if (Interlocked.Exchange(ref s_fileLockingWarningLogged, 1) == 0)
            {
                logger.LogWarning(
                    "Temp file retention is report-only because .NET file locking is disabled. CorrelationId={CorrelationId}",
                    run.CorrelationId);
            }

            return Task.CompletedTask;
        }

        // The enumeration has completed; only the bounded candidate list is acted on.
        foreach (StorageEntry candidate in selection.OldestCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProcessTempCandidate(run, candidate);
        }

        return Task.CompletedTask;
    }

    // Terminal failed scans (no retry scheduled) older than the retention period are deleted
    // like an owner delete: quota is released only after both copies are confirmed absent.
    internal async Task ApplyFailedScanRetentionAsync(
        StorageMaintenanceRun run,
        CancellationToken cancellationToken)
    {
        if (run.ScanFailedRetentionDays == 0)
        {
            return;
        }

        DateTimeOffset cutoff = run.StartedAtUtc.AddDays(-run.ScanFailedRetentionDays);
        dbContext.ChangeTracker.Clear();
        List<Guid> candidateIds = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.Status == FileRecordStatus.ScanFailed
                && record.NextScanAttemptAtUtc == null
                && record.StorageState != FileStorageState.Deleted
                && record.ScanCompletedAtUtc <= cutoff)
            .OrderBy(record => record.ScanCompletedAtUtc)
            .ThenBy(record => record.Id)
            .Select(record => record.Id)
            .Take(run.MaximumActionsPerPass)
            .ToListAsync(cancellationToken);

        foreach (Guid fileRecordId in candidateIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ApplyFailedScanRetentionAsync(run, fileRecordId, cutoff, cancellationToken);
        }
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

    private void ProcessTempCandidate(StorageMaintenanceRun run, StorageEntry candidate)
    {
        if (activeUploads.IsActive(candidate.Name))
        {
            run.DetectObject(StorageFinding.InFlightEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            return;
        }

        string path;
        try
        {
            path = storagePaths.GetTempPath(candidate.Name);
        }
        catch (InvalidOperationException)
        {
            run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            return;
        }

        if (!IsStillExpired(run, path, out StorageFinding reclassified))
        {
            if (reclassified != StorageFinding.Consistent)
            {
                run.DetectObject(reclassified, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
            }

            return;
        }

        ExclusiveOpenResult openResult = StorageInspector.TryOpenExclusive(
            path,
            out SafeFileHandle? exclusiveHandle);
        switch (openResult)
        {
            case ExclusiveOpenResult.Absent:
                return;
            case ExclusiveOpenResult.InUse:
                run.DetectObject(StorageFinding.InFlightEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                return;
            case ExclusiveOpenResult.Unverifiable:
                run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                return;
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

                return;
            }

            if (!run.Enforce)
            {
                return;
            }

            try
            {
                StoredFileRemover.DeleteAndConfirmAbsent(path);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                run.DetectObject(StorageFinding.UnverifiableEntry, StorageArea.Temp, null, StorageMaintenanceRun.ActionKept);
                logger.LogError(
                    "An expired temp file could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                    exception.GetType().Name,
                    run.CorrelationId);
                return;
            }
        }

        run.Resolve(StorageFinding.ExpiredTempFile);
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

    private async Task ApplyFailedScanRetentionAsync(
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
            return;
        }

        run.DetectRecord(
            StorageFinding.ExpiredFailedScan,
            record.Id,
            run.Enforce ? StorageMaintenanceRun.ActionDelete : StorageMaintenanceRun.ActionReportOnly);
        if (!run.Enforce)
        {
            return;
        }

        try
        {
            StoredFileRemover.DeleteAndConfirmAbsent(
                storagePaths.GetQuarantinePath(record.StorageName),
                storagePaths.GetCleanPath(record.StorageName));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The bytes may still be retained, so the record stays charged.
            run.DetectRecord(StorageFinding.UnverifiableEntry, record.Id, StorageMaintenanceRun.ActionKept);
            logger.LogError(
                "Stored bytes of expired failed scan {FileRecordId} could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                record.Id,
                exception.GetType().Name,
                run.CorrelationId);
            return;
        }

        ScanFailureCode? failureCode = record.LastScanFailureCode;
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
        try
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogCritical(
                "Persistence failed after stored bytes were removed for expired failed scan {FileRecordId} ({ExceptionType}). CorrelationId={CorrelationId}",
                record.Id,
                exception.GetType().Name,
                run.CorrelationId);
            throw;
        }

        run.Resolve(StorageFinding.ExpiredFailedScan);
    }
}
