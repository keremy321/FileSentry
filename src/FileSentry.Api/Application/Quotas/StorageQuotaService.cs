using System.Data;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FileSentry.Api.Application.Quotas;

public sealed class StorageQuotaService(
    FileSentryDbContext dbContext,
    StorageQuotaPolicy policy,
    ILogger<StorageQuotaService> logger)
{
    public const string QuotaExceededCode = "STORAGE_QUOTA_EXCEEDED";

    // Charged usage is derived from records whose bytes are still retained in quarantine or
    // clean storage. Deleted records and infected records whose bytes were removed are free.
    public async Task<long> GetChargedBytesAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        return await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.OwnerId == ownerId
                && record.StorageState != FileStorageState.Deleted)
            .SumAsync(record => record.SizeBytes, cancellationToken);
    }

    // An unlocked snapshot that uses the same charged bytes and quota as enforcement.
    public async Task<StorageUsageResponse> GetUsageAsync(
        Guid ownerId,
        CancellationToken cancellationToken)
    {
        long quotaBytes = policy.GetQuotaBytes(ownerId);
        long chargedBytes = await GetChargedBytesAsync(ownerId, cancellationToken);
        return new StorageUsageResponse(
            chargedBytes,
            quotaBytes,
            StorageQuotaPolicy.GetAvailableBytes(chargedBytes, quotaBytes));
    }

    // Unlocked fast-fail for owners that cannot fit even a one-byte upload. This check is
    // advisory only; EnforceWithinTransactionAsync is the authoritative check.
    public async Task RejectIfNoCapacityAsync(
        Guid ownerId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        long quotaBytes = policy.GetQuotaBytes(ownerId);
        long chargedBytes = await GetChargedBytesAsync(ownerId, cancellationToken);
        if (!StorageQuotaPolicy.Allows(chargedBytes, 1, quotaBytes))
        {
            logger.LogInformation(
                "Upload for owner {ActorUserId} was rejected before streaming because {ChargedBytes} charged bytes leave no capacity in the {QuotaBytes}-byte storage quota. CorrelationId={CorrelationId}",
                ownerId,
                chargedBytes,
                quotaBytes,
                correlationId);
            throw QuotaExceeded();
        }
    }

    // Serializes quota decisions per owner with a transaction-scoped advisory lock, then sums
    // committed usage. The lock is released by PostgreSQL on commit, rollback, or disconnect.
    public async Task EnforceWithinTransactionAsync(
        Guid ownerId,
        long additionalBytes,
        string correlationId,
        CancellationToken cancellationToken)
    {
        IDbContextTransaction transaction = dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Storage quota enforcement requires an active transaction.");
        if (transaction.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
        {
            // Under snapshot isolation the usage query could read a snapshot taken before the
            // lock was granted, so fail closed instead of enforcing on stale data.
            throw new InvalidOperationException(
                "Storage quota enforcement requires a READ COMMITTED transaction.");
        }

        long lockKey = StorageQuotaPolicy.GetOwnerLockKey(ownerId);
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({lockKey})",
            cancellationToken);

        long quotaBytes = policy.GetQuotaBytes(ownerId);
        long chargedBytes = await GetChargedBytesAsync(ownerId, cancellationToken);
        if (!StorageQuotaPolicy.Allows(chargedBytes, additionalBytes, quotaBytes))
        {
            logger.LogInformation(
                "Upload for owner {ActorUserId} was rejected because {ChargedBytes} charged bytes plus {UploadBytes} bytes exceed the {QuotaBytes}-byte storage quota. CorrelationId={CorrelationId}",
                ownerId,
                chargedBytes,
                additionalBytes,
                quotaBytes,
                correlationId);
            throw QuotaExceeded();
        }
    }

    private static FileIngestionException QuotaExceeded() => new(
        StatusCodes.Status409Conflict,
        QuotaExceededCode,
        "Storage quota exceeded",
        "The upload would exceed the storage quota for this account.");
}
