using System.Data;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Application.Storage;

// Detects inconsistencies between file records and stored bytes. The records pass only
// reports; the entry passes remove only bytes that no record is charged for (no row, a row
// already marked Deleted, or the temporary copy of an interrupted promotion), so reconciliation
// can never release or change charged usage.
public sealed class StorageReconciler(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    AuditEventWriter auditWriter,
    StorageMaintenanceState maintenanceState,
    ILogger<StorageReconciler> logger)
{
    private const int RecordPageSize = 500;

    private static readonly string QuarantineState = FileStorageState.Quarantine.ToString();
    private static readonly string CleanState = FileStorageState.Clean.ToString();
    private static readonly string ScanningStatus = FileRecordStatus.Scanning.ToString();
    private static readonly string InfectedStatus = FileRecordStatus.Infected.ToString();

    // Pages through retained records without locks, then confirms each suspicious record of
    // the page under a SKIP LOCKED row lock. Never writes. Scanning and infected records are
    // owned by the scanner worker and are excluded. Returns false if the time limit ended the pass
    // early; the next run then continues after the last page.
    internal async Task<bool> CheckRecordsAsync(
        StorageMaintenanceRun run,
        CancellationToken cancellationToken)
    {
        var recheck = new List<Guid>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            dbContext.ChangeTracker.Clear();
            List<FileRecord> page = await dbContext.FileRecords
                .FromSqlInterpolated($"""
                    SELECT f.*
                    FROM "FileRecords" AS f
                    WHERE f."StorageState" IN ({QuarantineState}, {CleanState})
                      AND f."Status" NOT IN ({ScanningStatus}, {InfectedStatus})
                      AND f."Id" > {run.Check.LastRecordId}
                    ORDER BY f."Id"
                    LIMIT {RecordPageSize}
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                return true;
            }

            recheck.Clear();
            foreach (FileRecord record in page)
            {
                if (InspectRecord(record) != StorageFinding.Consistent)
                {
                    recheck.Add(record.Id);
                }
            }

            foreach (Guid fileRecordId in recheck)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await RecheckRecordAsync(run, fileRecordId, cancellationToken);
            }

            run.Check.LastRecordId = page[^1].Id;
            if (page.Count < RecordPageSize)
            {
                return true;
            }

            if (run.IsTimeUp)
            {
                return false;
            }
        }
    }

    // Finds unreferenced bytes in quarantine or clean storage and, in Enforce mode, removes
    // them under the per-file advisory lock. More candidates in the complete area than the limit
    // per pass mean no action at all (circuit breaker against restores and wrong mounts). Listing
    // and removing can both go on in later runs of the same check. Returns false if the time limit ended this run
    // early.
    internal async Task<bool> CheckEntriesAsync(
        StorageMaintenanceRun run,
        StorageArea area,
        CancellationToken cancellationToken)
    {
        StorageAreaProgress progress = area switch
        {
            StorageArea.Quarantine => run.Check.Quarantine,
            StorageArea.Clean => run.Check.Clean,
            _ => throw new ArgumentOutOfRangeException(nameof(area))
        };

        // Nothing is removed before the breaker decided over the complete area. Acting on a part
        // would turn one blocked mass deletion into many small ones.
        while (progress.Approved is null)
        {
            try
            {
                await ListNextPartitionAsync(run, area, progress, cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The area could not be fully enumerated; abandon it without acting and exclude it
                // from every later pass of this run (fail closed).
                run.MarkAreaUnverifiable(area, exception);
                return true;
            }

            if (progress.IsListed)
            {
                DecideOnListing(run, area, progress);
            }

            bool isDone = progress.Approved is { Count: 0 };
            if (!isDone && run.IsTimeUp)
            {
                progress.IsSplit |= progress.Approved is null;
                return false;
            }
        }

        while (progress.Approved.TryDequeue(out UnreferencedCandidate? candidate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!run.VerifyArea(area))
            {
                return true;
            }

            await ProcessCandidateAsync(run, area, candidate, cancellationToken);
            if (progress.Approved.Count > 0 && run.IsTimeUp)
            {
                return false;
            }
        }

        return true;
    }

    private async Task ListNextPartitionAsync(
        StorageMaintenanceRun run,
        StorageArea area,
        StorageAreaProgress progress,
        CancellationToken cancellationToken)
    {
        string root = run.GetRootPath(area);
        if (progress.PartitionCount == 0)
        {
            progress.StartListing(StoragePartitions.ChooseCount(
                StorageInspector.CountEntries(root, cancellationToken),
                maintenanceState.EntriesPerPartition));
        }

        UnreferencedSelection selection = await StorageCandidateSelector.SelectUnreferencedAsync(
            StorageInspector.EnumerateEntries(
                root,
                name =>
                {
                    // Every step reads all names, also the many that belong to other parts.
                    cancellationToken.ThrowIfCancellationRequested();
                    return StoragePartitions.GetIndex(name, progress.PartitionCount) == progress.NextPartition;
                }),
            area,
            LookupStorageStatesAsync,
            run.StartedAtUtc,
            run.MinimumAge,
            run.MaximumActionsPerPass,
            (finding, entryName, objectId) =>
            {
                // The first listing already counted the others. A file that was a candidate then has no
                // finding yet.
                if (progress.FirstListing?.Contains(entryName) == false)
                {
                    return;
                }

                if (finding == StorageFinding.UnexpectedEntry)
                {
                    // Counted only: names of unexpected entries are never logged.
                    progress.UnexpectedEntries++;
                    run.Count(finding);
                }
                else
                {
                    run.DetectObject(finding, area, objectId, StorageMaintenanceRun.ActionKept);
                }
            },
            cancellationToken);
        progress.Listed = progress.Listed.Add(selection, run.MaximumActionsPerPass);
        progress.NextPartition++;
    }

    // The circuit breaker. It only ever sees the listing of the complete area.
    private void DecideOnListing(StorageMaintenanceRun run, StorageArea area, StorageAreaProgress progress)
    {
        if (progress.UnexpectedEntries > 0)
        {
            logger.LogWarning(
                "Storage area {StorageArea} contains {Count} unexpected entries; they were left in place. CorrelationId={CorrelationId}",
                area,
                progress.UnexpectedEntries,
                run.CorrelationId);
        }

        UnreferencedSelection listed = progress.Listed;
        if (listed.CandidateCount > run.MaximumActionsPerPass)
        {
            run.Count(StorageFinding.CircuitOpen);
            run.Count(StorageFinding.OrphanedFile, listed.OrphanedCount);
            run.Count(StorageFinding.DeletedRecordFile, listed.DeletedRecordFileCount);
            run.Count(StorageFinding.InterruptedPromotion, listed.InterruptedPromotionCount);
            logger.LogWarning(
                "Storage maintenance pass {StorageArea} found {CandidateCount} candidates above the per-pass limit {Limit}; no actions were taken. CorrelationId={CorrelationId}",
                area,
                listed.CandidateCount,
                run.MaximumActionsPerPass,
                run.CorrelationId);
            progress.Approved = [];
            return;
        }

        if (progress.FirstListing is null)
        {
            if (progress.IsSplit && listed.CandidateCount > 0)
            {
                // Its parts are from different times. Many files that became candidates in between,
                // because they reached the minimum age or a backup was restored, can be missing in
                // the count. So the area is listed again, and only candidates of both listings are
                // approved. All of these existed when the second listing began, and it counted
                // everything that did.
                progress.ListAgain();
                return;
            }

            progress.Approved = new Queue<UnreferencedCandidate>(listed.Candidates);
            return;
        }

        progress.Approved = [];
        foreach (UnreferencedCandidate candidate in listed.Candidates)
        {
            if (progress.FirstListing.Contains(candidate.EntryName))
            {
                progress.Approved.Enqueue(candidate);
            }
            else
            {
                // It became a candidate during this check, so the next one decides over it.
                run.DetectObject(candidate.Finding, area, candidate.FileId, StorageMaintenanceRun.ActionKept);
            }
        }
    }

    // Decides whether the temporary copy of a promotion can be removed. The record's own bytes must
    // be complete where the record says they are, or the copy could be the last complete one. And
    // the copy must hold nothing else. Returns the finding to report, and null if it can be removed.
    private async Task<StorageFinding?> FindReasonToKeepAsync(
        FileRecord record,
        string copyPath,
        CancellationToken cancellationToken)
    {
        string path = record.StorageState == FileStorageState.Clean
            ? storagePaths.GetCleanPath(record.StorageName)
            : storagePaths.GetQuarantinePath(record.StorageName);
        if (StoredFileOpener.TryOpenRead(path, record.SizeBytes, bufferSize: 0, out FileStream? own)
            != StoredFileStatus.Available)
        {
            return StorageFinding.InterruptedPromotion;
        }

        await using FileStream ownContent = own!;
        try
        {
            if (!await StoredFilePromotion.HasContentAsync(ownContent, record.Sha256, cancellationToken))
            {
                return StorageFinding.InterruptedPromotion;
            }

            if (StoredFileOpener.TryOpenRead(copyPath, expectedSizeBytes: null, bufferSize: 0, out FileStream? copy)
                != StoredFileStatus.Available)
            {
                return StorageFinding.UnverifiableEntry;
            }

            await using FileStream copyContent = copy!;
            return await StoredFilePromotion.IsPartOfAsync(
                copyContent,
                ownContent,
                allowZeroBlocks: true,
                cancellationToken)
                    ? null
                    : StorageFinding.ContentMismatch;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return StorageFinding.UnverifiableEntry;
        }
    }

    private async Task RecheckRecordAsync(
        StorageMaintenanceRun run,
        Guid fileRecordId,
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
                  AND f."StorageState" IN ({QuarantineState}, {CleanState})
                  AND f."Status" NOT IN ({ScanningStatus}, {InfectedStatus})
                FOR UPDATE SKIP LOCKED
                """)
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            // Locked by the scanner or an owner operation, or no longer eligible.
            run.DetectRecord(StorageFinding.RecordBusy, fileRecordId, StorageMaintenanceRun.ActionNone);
        }
        else
        {
            StorageFinding finding = InspectRecord(record);
            if (finding != StorageFinding.Consistent)
            {
                // Record findings are report-only: changing them could release charged quota.
                run.DetectRecord(finding, record.Id, StorageMaintenanceRun.ActionNone);
            }
        }

        await transaction.RollbackAsync(CancellationToken.None);
    }

    private StorageFinding InspectRecord(FileRecord record)
    {
        string quarantinePath;
        string cleanPath;
        try
        {
            quarantinePath = storagePaths.GetQuarantinePath(record.StorageName);
            cleanPath = storagePaths.GetCleanPath(record.StorageName);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ArgumentException)
        {
            return StorageFinding.UnverifiableEntry;
        }

        StorageProbe quarantine = StorageInspector.Probe(quarantinePath);
        StorageProbe clean = StorageInspector.Probe(cleanPath);
        return record.StorageState == FileStorageState.Quarantine
            ? StorageReconciliationPolicy.DecideRecord(
                record.StorageState,
                quarantine,
                clean,
                record.SizeBytes)
            : StorageReconciliationPolicy.DecideRecord(
                record.StorageState,
                clean,
                quarantine,
                record.SizeBytes);
    }

    private async Task<IReadOnlyDictionary<string, FileStorageState>> LookupStorageStatesAsync(
        IReadOnlyList<string> storageNames,
        CancellationToken cancellationToken)
    {
        string[] names = [.. storageNames];
        return await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => names.Contains(record.StorageName))
            .Select(record => new { record.StorageName, record.StorageState })
            .ToDictionaryAsync(
                record => record.StorageName,
                record => record.StorageState,
                StringComparer.Ordinal,
                cancellationToken);
    }

    private async Task ProcessCandidateAsync(
        StorageMaintenanceRun run,
        StorageArea area,
        UnreferencedCandidate candidate,
        CancellationToken cancellationToken)
    {
        string path;
        try
        {
            path = candidate.IsPromotionCopy
                ? storagePaths.GetPromotionPath(candidate.StorageName)
                : area == StorageArea.Quarantine
                    ? storagePaths.GetQuarantinePath(candidate.StorageName)
                    : storagePaths.GetCleanPath(candidate.StorageName);
        }
        catch (InvalidOperationException)
        {
            run.DetectObject(
                StorageFinding.UnverifiableEntry,
                area,
                candidate.FileId,
                StorageMaintenanceRun.ActionKept);
            return;
        }

        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);

        // Ingestion holds this lock from before the bytes appear until its row commits or rolls
        // back, so acquiring it proves no upload of this identifier is in flight.
        long fileKey = StorageLockKeys.GetFileKey(candidate.FileId);
        bool locked = await dbContext.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({fileKey}) AS \"Value\"")
            .SingleAsync(cancellationToken);
        if (!locked)
        {
            run.DetectObject(
                StorageFinding.InFlightEntry,
                area,
                candidate.FileId,
                StorageMaintenanceRun.ActionKept);
            return;
        }

        // Rows are only inserted while holding the file lock, so under it the absence of a
        // committed row is stable.
        var row = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.StorageName == candidate.StorageName)
            .Select(record => new { record.Id, record.StorageState, record.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is not null
            && row.StorageState != FileStorageState.Deleted
            && !candidate.IsPromotionCopy)
        {
            // Committed since listing: a charged record owns these bytes.
            return;
        }

        FileRecord? lockedRow = null;
        if (row is not null)
        {
            // A promotion holds this lock while it copies.
            string rowState = row.StorageState.ToString();
            lockedRow = await dbContext.FileRecords
                .FromSqlInterpolated($"""
                    SELECT f.*
                    FROM "FileRecords" AS f
                    WHERE f."Id" = {row.Id}
                      AND f."StorageState" = {rowState}
                    FOR UPDATE SKIP LOCKED
                    """)
                .AsNoTracking()
                .SingleOrDefaultAsync(cancellationToken);
            if (lockedRow is null)
            {
                run.DetectObject(
                    StorageFinding.RecordBusy,
                    area,
                    candidate.FileId,
                    StorageMaintenanceRun.ActionKept);
                return;
            }
        }

        StorageProbe probe = StorageInspector.Probe(path);
        if (probe.Status == StorageProbeStatus.Absent)
        {
            return;
        }

        if (probe.Status == StorageProbeStatus.Unverifiable)
        {
            run.DetectObject(
                StorageFinding.UnverifiableEntry,
                area,
                candidate.FileId,
                StorageMaintenanceRun.ActionKept);
            return;
        }

        StorageFinding finding = candidate.IsPromotionCopy
            ? StorageReconciliationPolicy.DecidePromotionEntry(
                row?.StorageState,
                probe.LastWriteUtc,
                run.StartedAtUtc,
                run.MinimumAge)
            : StorageReconciliationPolicy.DecideUnreferencedEntry(
                row?.StorageState,
                probe.LastWriteUtc,
                run.StartedAtUtc,
                run.MinimumAge);
        if (finding is not (StorageFinding.OrphanedFile
            or StorageFinding.DeletedRecordFile
            or StorageFinding.InterruptedPromotion))
        {
            if (finding != StorageFinding.Consistent)
            {
                run.DetectObject(finding, area, candidate.FileId, StorageMaintenanceRun.ActionKept);
            }

            return;
        }

        // A worker that lost its database connection no longer holds the row lock, but it holds
        // the copy open for as long as it writes.
        SafeFileHandle? exclusiveHandle = null;
        if (candidate.IsPromotionCopy)
        {
            ExclusiveOpenResult openResult =
                StorageInspector.TryOpenExclusive(path, out exclusiveHandle);
            if (openResult != ExclusiveOpenResult.Acquired)
            {
                if (openResult != ExclusiveOpenResult.Absent)
                {
                    run.DetectObject(
                        openResult == ExclusiveOpenResult.InUse
                            ? StorageFinding.InFlightEntry
                            : StorageFinding.UnverifiableEntry,
                        area,
                        candidate.FileId,
                        StorageMaintenanceRun.ActionKept);
                }

                return;
            }
        }

        using SafeFileHandle? heldUntilRemoved = exclusiveHandle;
        if (finding == StorageFinding.InterruptedPromotion
            && await FindReasonToKeepAsync(lockedRow!, path, cancellationToken) is StorageFinding reason)
        {
            run.DetectObject(reason, area, candidate.FileId, StorageMaintenanceRun.ActionKept);
            return;
        }

        if (run.Enforce
            && (!await run.IsStorageVerifiedAsync(dbContext, cancellationToken) || !run.VerifyArea(area)))
        {
            return;
        }

        run.DetectObject(
            finding,
            area,
            candidate.FileId,
            run.Enforce ? StorageMaintenanceRun.ActionRemove : StorageMaintenanceRun.ActionReportOnly);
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
            run.DetectObject(
                StorageFinding.UnverifiableEntry,
                area,
                candidate.FileId,
                StorageMaintenanceRun.ActionKept);
            if (run.ShouldLogFailure())
            {
                logger.LogError(
                    "Unreferenced bytes {StorageObjectId} in {StorageArea} could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                    candidate.FileId,
                    area,
                    exception.GetType().Name,
                    run.CorrelationId);
            }

            return;
        }

        run.Resolve(finding);
        auditWriter.Add(
            AuditEventType.OrphanedStorageRemoved,
            run.CorrelationId,
            fileRecordId: candidate.FileId,
            previousStatus: lockedRow?.Status,
            newStatus: lockedRow?.Status);
        try
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The bytes are gone and no charged record referenced them, so state has converged;
            // only the audit row is lost.
            logger.LogError(
                "Unreferenced bytes {StorageObjectId} in {StorageArea} were removed but the audit event could not be persisted ({ExceptionType}). CorrelationId={CorrelationId}",
                candidate.FileId,
                area,
                exception.GetType().Name,
                run.CorrelationId);
            throw;
        }
    }
}
