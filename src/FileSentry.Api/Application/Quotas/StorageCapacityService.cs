using System.Data;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Quotas;

// Admits uploads against the physical free space and the optional total cap.
//
// The total cap counts the retained bytes of every owner's records, the uncharged bytes last
// found in storage, and the full reservation of every upload and promotion in progress.
public sealed class StorageCapacityService(
    FileSentryDbContext dbContext,
    StorageCapacityGuard guard,
    UnchargedStorageMeasurement measurement,
    IOptions<StorageCapacityOptions> options,
    RepeatedWarningFilter warningFilter,
    ILogger<StorageCapacityService> logger)
{
    public const string CapacityExceededCode = "STORAGE_CAPACITY_EXCEEDED";

    // Identical for every cause, so a caller cannot tell a full disk from a reached cap or from
    // unreadable free space, and learns no sizes.
    public static FileIngestionException CapacityExceeded() => new(
        StatusCodes.Status507InsufficientStorage,
        CapacityExceededCode,
        "Storage capacity exceeded",
        "The service cannot store more files at the moment.");

    // Reserves the worst-case space of one upload before its body is read. The caller disposes
    // the reservation after the upload's bytes were stored, removed, or deliberately kept.
    public async Task<StorageCapacityGuard.Reservation> ReserveUploadAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        StorageCapacityGuard.Reservation? reservation = guard.TryReserveUpload();
        if (reservation is null)
        {
            logger.Log(
                warningFilter.GetLevel("upload-space", LogLevel.Warning, LogLevel.Information),
                "Upload was rejected before streaming because free storage space is too low or unknown. CorrelationId={CorrelationId}",
                correlationId);
            throw CapacityExceeded();
        }

        try
        {
            await RejectIfTotalCapReachedAsync(correlationId, cancellationToken);
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    // The authoritative check for committed bytes, valid across owners and processes. Call it
    // while holding the owner lock and before taking the per-file lock. The lock is released by
    // PostgreSQL on commit, rollback, or disconnect.
    public async Task EnforceTotalCapWithinTransactionAsync(
        long additionalBytes,
        string correlationId,
        CancellationToken cancellationToken)
    {
        long maximumTotalBytes = options.Value.MaximumTotalBytes;
        if (maximumTotalBytes == 0)
        {
            return;
        }

        IDbContextTransaction transaction = dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Total storage enforcement requires an active transaction.");
        if (transaction.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
        {
            // The sum must use a snapshot taken after the lock was granted.
            throw new InvalidOperationException(
                "Total storage enforcement requires a READ COMMITTED transaction.");
        }

        long lockKey = StorageLockKeys.TotalCapacityKey;
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({lockKey})",
            cancellationToken);

        long storedBytes = await GetTotalChargedBytesAsync(cancellationToken)
            + guard.Uncharged.CurrentBytes;
        if (!StorageQuotaPolicy.Allows(storedBytes, additionalBytes, maximumTotalBytes))
        {
            LogTotalCapReached(storedBytes, additionalBytes, maximumTotalBytes, correlationId);
            throw CapacityExceeded();
        }
    }

    // Reports bytes an upload leaves in storage without a charged record. Call it before
    // releasing the upload's reservation, so the bytes are counted without a gap.
    public void RecordUnchargedBytes(long bytes) => guard.Uncharged.Add(bytes);

    // Keeps the bytes on disk within the cap while uploads are still running, which the check
    // at commit cannot see.
    private async Task RejectIfTotalCapReachedAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        long maximumTotalBytes = options.Value.MaximumTotalBytes;
        if (maximumTotalBytes == 0)
        {
            return;
        }

        // Reservations are read first. An upload that finishes in between is then counted
        // twice, as reserved and as stored, instead of not at all. Two uploads competing for
        // the last space may therefore both be rejected, but never both admitted.
        long reservedBytes = guard.ReservedBytes;
        long unchargedBytes;
        try
        {
            unchargedBytes = await measurement.GetBytesAsync(cancellationToken);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            // The measurement ends when the API stops.
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation(
                "Upload was rejected because stored bytes could not be measured ({ExceptionType}). CorrelationId={CorrelationId}",
                exception.GetType().Name,
                correlationId);
            throw CapacityExceeded();
        }

        long storedBytes = await GetTotalChargedBytesAsync(cancellationToken) + unchargedBytes;
        if (!StorageQuotaPolicy.Allows(storedBytes, reservedBytes, maximumTotalBytes))
        {
            LogTotalCapReached(storedBytes, reservedBytes, maximumTotalBytes, correlationId);
            throw CapacityExceeded();
        }
    }

    private Task<long> GetTotalChargedBytesAsync(CancellationToken cancellationToken) =>
        dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.StorageState != FileStorageState.Deleted)
            .SumAsync(record => record.SizeBytes, cancellationToken);

    private void LogTotalCapReached(
        long storedBytes,
        long additionalBytes,
        long maximumTotalBytes,
        string correlationId) =>
        logger.Log(
            warningFilter.GetLevel("total-cap", LogLevel.Warning, LogLevel.Information),
            "Upload was rejected because {StoredBytes} stored bytes plus {AdditionalBytes} bytes exceed the {MaximumTotalBytes}-byte total storage limit. CorrelationId={CorrelationId}",
            storedBytes,
            additionalBytes,
            maximumTotalBytes,
            correlationId);
}
