using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FileSentry.Api.Application.Files;

public sealed class FileAccessService(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    AuditEventWriter auditWriter,
    TimeProvider timeProvider,
    ILogger<FileAccessService> logger)
{
    public async Task<IReadOnlyList<FileMetadataResponse>> ListAsync(
        Guid ownerId,
        CancellationToken cancellationToken)
    {
        return await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.OwnerId == ownerId)
            .OrderByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id)
            .Select(record => new FileMetadataResponse(
                record.Id,
                record.OriginalFileName,
                record.SizeBytes,
                record.Sha256,
                record.DetectedMediaType,
                record.Status.ToString(),
                record.CreatedAtUtc,
                record.UpdatedAtUtc))
            .ToListAsync(cancellationToken);
    }

    public async Task<FileListPage> ListPageAsync(
        Guid ownerId,
        FileListPageRequest page,
        CancellationToken cancellationToken)
    {
        IQueryable<FileRecord> records = dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.OwnerId == ownerId);
        if (page.Cursor is FileListCursor cursor)
        {
            // PostgreSQL evaluates this row comparison, so IDs use its UUID order, exactly like
            // the ORDER BY below.
            records = records.Where(record => EF.Functions.LessThan(
                ValueTuple.Create(record.CreatedAtUtc, record.Id),
                ValueTuple.Create(cursor.CreatedAtUtc, cursor.FileId)));
        }

        // One extra row shows whether another page exists.
        List<FileMetadataResponse> files = await records
            .OrderByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id)
            .Take(page.Limit + 1)
            .Select(record => new FileMetadataResponse(
                record.Id,
                record.OriginalFileName,
                record.SizeBytes,
                record.Sha256,
                record.DetectedMediaType,
                record.Status.ToString(),
                record.CreatedAtUtc,
                record.UpdatedAtUtc))
            .ToListAsync(cancellationToken);
        if (files.Count <= page.Limit)
        {
            return new FileListPage(files, null);
        }

        files.RemoveAt(page.Limit);
        FileMetadataResponse last = files[^1];
        return new FileListPage(files, new FileListCursor(last.CreatedAtUtc, last.FileId));
    }

    public async Task<FileMetadataResponse> GetMetadataAsync(
        Guid ownerId,
        Guid fileId,
        CancellationToken cancellationToken)
    {
        FileMetadataResponse? response = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.OwnerId == ownerId && record.Id == fileId)
            .Select(record => new FileMetadataResponse(
                record.Id,
                record.OriginalFileName,
                record.SizeBytes,
                record.Sha256,
                record.DetectedMediaType,
                record.Status.ToString(),
                record.CreatedAtUtc,
                record.UpdatedAtUtc))
            .SingleOrDefaultAsync(cancellationToken);

        return response ?? throw NotFound();
    }

    public async Task<FileDownload> OpenDownloadAsync(
        Guid ownerId,
        Guid fileId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        DownloadRecord? record = await dbContext.FileRecords
            .AsNoTracking()
            .Where(candidate => candidate.OwnerId == ownerId && candidate.Id == fileId)
            .Select(candidate => new DownloadRecord(
                candidate.Id,
                candidate.OriginalFileName,
                candidate.StorageName,
                candidate.StorageState,
                candidate.SizeBytes,
                candidate.DetectedMediaType,
                candidate.Status))
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            throw NotFound();
        }

        if (record.Status != FileRecordStatus.Clean)
        {
            throw new FileAccessException(
                StatusCodes.Status409Conflict,
                "FILE_NOT_CLEAN",
                "File is not available for download",
                "Only files with a conclusive clean scan result can be downloaded.");
        }

        if (record.StorageState != FileStorageState.Clean)
        {
            throw ContentUnavailable(record.Id);
        }

        EnsureStorageIsVerified(storageIdentity.IsVerified());
        try
        {
            string cleanPath = storagePaths.GetCleanPath(record.StorageName);
            StoredFileStatus status = StoredFileOpener.TryOpenRead(
                cleanPath,
                record.SizeBytes,
                bufferSize: 64 * 1024,
                out FileStream? content);
            if (content is null)
            {
                logger.LogWarning(
                    "Opening trusted clean content failed for file record {FileRecordId} ({StoredFileStatus}).",
                    record.Id,
                    status);
                throw ContentUnavailable(record.Id);
            }

            string safeDownloadName = FileNameSanitizer.Sanitize(record.OriginalFileName);
            if (string.IsNullOrWhiteSpace(safeDownloadName))
            {
                safeDownloadName = "download";
            }

            try
            {
                auditWriter.Add(
                    AuditEventType.FileDownloaded,
                    correlationId,
                    ownerId,
                    record.Id,
                    record.Status,
                    record.Status);
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                await content.DisposeAsync();
                logger.LogError(
                    exception,
                    "Audit persistence prevented download of file {FileRecordId}. CorrelationId={CorrelationId}",
                    record.Id,
                    correlationId);
                throw;
            }

            logger.LogInformation(
                "Clean file {FileRecordId} was downloaded. CorrelationId={CorrelationId}",
                record.Id,
                correlationId);
            return new FileDownload(content, record.DetectedMediaType, safeDownloadName);
        }
        catch (FileAccessException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogDebug(
                "Opening trusted clean content failed for file record {FileRecordId} ({ExceptionType}).",
                record.Id,
                exception.GetType().Name);
            throw ContentUnavailable(record.Id);
        }
    }

    public async Task DeleteAsync(
        Guid ownerId,
        Guid fileId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        FileRecord? record = await dbContext.FileRecords
            .FromSqlInterpolated($$"""
                SELECT f.*
                FROM "FileRecords" AS f
                WHERE f."OwnerId" = {{ownerId}}
                  AND f."Id" = {{fileId}}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
        {
            throw NotFound();
        }

        // In other storage the bytes look deleted although they still exist. So the check is repeated before the
        // record says that they are gone.
        EnsureStorageIsVerified(await storageIdentity.IsVerifiedAsync(dbContext, cancellationToken));
        try
        {
            DeleteStoredBytes(record.StorageName);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Stored bytes could not be deleted for file record {FileRecordId} ({ExceptionType}).",
                record.Id,
                exception.GetType().Name);
            throw new FileAccessException(
                StatusCodes.Status500InternalServerError,
                "FILE_DELETE_FAILED",
                "File deletion failed",
                "The file could not be deleted safely.");
        }

        EnsureStorageIsVerified(storageIdentity.IsVerified());
        if (record.ActiveScanAttemptId is Guid attemptId)
        {
            ScanAttempt? attempt = await dbContext.ScanAttempts.SingleOrDefaultAsync(
                candidate => candidate.Id == attemptId,
                cancellationToken);
            if (attempt is not null && attempt.CompletedAtUtc is null)
            {
                attempt.CompletedAtUtc = timeProvider.GetUtcNow();
                attempt.Result = ScanAttemptResult.Failed;
                attempt.FailureCode = ScanFailureCode.WorkerInterrupted;
                attempt.IsRetryable = false;
            }
        }

        FileRecordStatus previousStatus = record.Status;
        record.Status = FileRecordStatus.Deleted;
        record.StorageState = FileStorageState.Deleted;
        record.ActiveScanAttemptId = null;
        record.ScanningStartedAtUtc = null;
        record.NextScanAttemptAtUtc = null;
        record.UpdatedAtUtc = timeProvider.GetUtcNow();
        auditWriter.Add(
            AuditEventType.FileDeleted,
            correlationId,
            ownerId,
            record.Id,
            previousStatus,
            FileRecordStatus.Deleted);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogCritical(
                exception,
                "Persistence failed after stored bytes were removed for file {FileRecordId}. CorrelationId={CorrelationId}",
                record.Id,
                correlationId);
            throw;
        }
        logger.LogInformation(
            "File {FileRecordId} transitioned from {PreviousStatus} to {NewStatus}. CorrelationId={CorrelationId}",
            record.Id,
            previousStatus,
            FileRecordStatus.Deleted,
            correlationId);
    }

    private static void EnsureStorageIsVerified(bool isVerified)
    {
        if (!isVerified)
        {
            throw new FileAccessException(
                StatusCodes.Status503ServiceUnavailable,
                StorageIdentityGate.ErrorCode,
                StorageIdentityGate.ErrorTitle,
                StorageIdentityGate.ErrorDetail);
        }
    }

    private void DeleteStoredBytes(string storageName)
    {
        StoredFileRemover.DeleteAndConfirmAbsent(
            storagePaths.GetQuarantinePath(storageName),
            // Before the final name, which a copy can only get while it has its temporary one.
            storagePaths.GetPromotionPath(storageName),
            storagePaths.GetCleanPath(storageName));
    }

    private FileAccessException ContentUnavailable(Guid fileId)
    {
        logger.LogError(
            "Database state is clean but trusted content is unavailable for file record {FileRecordId}.",
            fileId);
        return new FileAccessException(
            StatusCodes.Status500InternalServerError,
            "FILE_CONTENT_UNAVAILABLE",
            "File content is unavailable",
            "The clean file content is not available.");
    }

    private static FileAccessException NotFound() => new(
        StatusCodes.Status404NotFound,
        "FILE_NOT_FOUND",
        "File not found",
        "The requested file was not found.");

    private sealed record DownloadRecord(
        Guid Id,
        string OriginalFileName,
        string StorageName,
        FileStorageState StorageState,
        long SizeBytes,
        string DetectedMediaType,
        FileRecordStatus Status);
}
