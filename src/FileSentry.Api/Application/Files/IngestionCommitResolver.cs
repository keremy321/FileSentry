using System.Data;
using System.Data.Common;
using System.Globalization;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FileSentry.Api.Application.Files;

public enum IngestionCommitOutcome
{
    // Definitely not committed: the upload's bytes may be removed.
    NotCommitted = 0,

    // Definitely committed: the bytes belong to a charged record.
    Committed = 1,

    // Could not be determined: the bytes are kept for storage reconciliation.
    Unknown = 2
}

// Resolves an upload whose commit acknowledgement failed. Ingestion holds the per-file
// advisory lock until its transaction ends, and PostgreSQL makes a commit visible before it
// releases that transaction's locks. Once a fresh session holds the lock, the original
// transaction has therefore either committed (row visible) or aborted (no row).
public sealed class IngestionCommitResolver(
    IServiceScopeFactory scopeFactory,
    ILogger<IngestionCommitResolver> logger)
{
    public static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(15);

    // Never throws for database, timeout, or cancellation failures; those resolve to Unknown.
    public async Task<IngestionCommitOutcome> ResolveAsync(Guid fileId)
    {
        using var timeout = new CancellationTokenSource(OverallTimeout);
        try
        {
            // A new scope yields a new DbContext and therefore a separate pooled connection.
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            await using IDbContextTransaction transaction =
                await dbContext.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    timeout.Token);
            string lockTimeoutMilliseconds = ((long)LockWaitTimeout.TotalMilliseconds)
                .ToString(CultureInfo.InvariantCulture);
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT set_config('lock_timeout', {lockTimeoutMilliseconds}, true)",
                timeout.Token);
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({StorageLockKeys.GetFileKey(fileId)})",
                timeout.Token);

            // A new READ COMMITTED statement snapshot taken after the lock is granted sees the
            // original commit if it happened.
            bool exists = await dbContext.FileRecords
                .AsNoTracking()
                .AnyAsync(record => record.Id == fileId, timeout.Token);
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception exception) when (
                exception is DbException or InvalidOperationException)
            {
                // The outcome is already known; the server ends the transaction regardless.
            }

            return exists ? IngestionCommitOutcome.Committed : IngestionCommitOutcome.NotCommitted;
        }
        catch (Exception exception) when (
            exception is DbException
                or InvalidOperationException
                or OperationCanceledException
                or TimeoutException)
        {
            logger.LogError(
                "Commit outcome for upload {FileRecordId} could not be resolved ({ExceptionType}).",
                fileId,
                exception.GetType().Name);
            return IngestionCommitOutcome.Unknown;
        }
    }
}
