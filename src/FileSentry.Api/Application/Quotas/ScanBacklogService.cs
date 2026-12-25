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

// Limits the files of all owners that wait for a scan, a repeated scan, or a promotion. Only an
// upload adds such a file; every other change keeps the number or lowers it.
public sealed class ScanBacklogService(
    FileSentryDbContext dbContext,
    ScanBacklogGuard guard,
    IOptions<ScanBacklogOptions> options,
    RepeatedWarningFilter warningFilter,
    ILogger<ScanBacklogService> logger)
{
    public const string BacklogFullCode = "SCAN_BACKLOG_FULL";

    // Fixed, so it says nothing about the backlog. A working scanner finishes files long before.
    public const int RetryAfterSeconds = 30;

    private readonly int _limit = options.Value.WaitingFileLimit;

    // Takes one place before the request body is read. The caller disposes it when the upload has
    // ended, whatever its result was. Not authoritative, because other processes are not counted.
    public async Task<ScanBacklogGuard.Reservation> ReserveUploadAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        // The place is taken before the files are counted. An upload that finishes in between is
        // then counted twice instead of not at all.
        ScanBacklogGuard.Reservation reservation = guard.Reserve();
        try
        {
            if (_limit == 0)
            {
                return reservation;
            }

            if (reservation.Position <= _limit)
            {
                await using IDbContextTransaction transaction =
                    await dbContext.Database.BeginTransactionAsync(
                        IsolationLevel.ReadCommitted,
                        cancellationToken);
                await AllowOnlyIndexScansAsync(cancellationToken);
                if (!await HasMoreWaitingFilesThanAsync(
                    _limit - reservation.Position,
                    cancellationToken))
                {
                    return reservation;
                }
            }

            throw BacklogFull(correlationId);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    // The authoritative check, valid across owners and processes. Call it after the upload's own
    // record was inserted and directly before the commit, as the last lock of the transaction:
    // uploads of all owners wait for each other from here until the commit.
    public async Task EnforceWithinTransactionAsync(
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_limit == 0)
        {
            return;
        }

        IDbContextTransaction transaction = dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Scan backlog enforcement requires an active transaction.");
        if (transaction.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
        {
            // The count must use a snapshot taken after the lock was granted.
            throw new InvalidOperationException(
                "Scan backlog enforcement requires a READ COMMITTED transaction.");
        }

        await AllowOnlyIndexScansAsync(cancellationToken);
        long lockKey = StorageLockKeys.ScanBacklogKey;
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({lockKey})",
            cancellationToken);

        // The upload's own record counts here, so the limit itself is allowed.
        if (await HasMoreWaitingFilesThanAsync(_limit, cancellationToken))
        {
            throw BacklogFull(correlationId);
        }
    }

    // Only index scans stop reading at the limit. With missing or old statistics PostgreSQL could
    // otherwise read the whole backlog or table first. Ends with the transaction.
    private Task AllowOnlyIndexScansAsync(CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlAsync(
            $"SELECT set_config('enable_seqscan', 'off', true), set_config('enable_bitmapscan', 'off', true)",
            cancellationToken);

    // One statement, so a file that changes its state meanwhile is counted exactly once. The three
    // parts instead of one condition with OR let PostgreSQL read the index entries one after the
    // other and stop at the first one above the count. The order in the last part selects the index
    // that contains the planned time, so failed files without one are never read.
    private Task<bool> HasMoreWaitingFilesThanAsync(int count, CancellationToken cancellationToken)
    {
        IQueryable<FileRecord> records = dbContext.FileRecords.AsNoTracking();
        return records.Where(record => record.Status == FileRecordStatus.PendingScan)
            .Select(record => record.Status)
            .Concat(records.Where(record => record.Status == FileRecordStatus.Scanning)
                .Select(record => record.Status))
            .Concat(records.Where(record => record.Status == FileRecordStatus.ScanFailed
                    && record.NextScanAttemptAtUtc != null)
                .OrderBy(record => record.NextScanAttemptAtUtc)
                .Take(count + 1)
                .Select(record => record.Status))
            .Skip(count)
            .AnyAsync(cancellationToken);
    }

    private FileIngestionException BacklogFull(string correlationId)
    {
        logger.Log(
            warningFilter.GetLevel("scan-backlog", LogLevel.Warning, LogLevel.Information),
            "Upload was rejected because {MaximumWaitingFiles} files, including uploads in progress, already wait for a scan result. CorrelationId={CorrelationId}",
            _limit,
            correlationId);
        return new FileIngestionException(
            StatusCodes.Status503ServiceUnavailable,
            BacklogFullCode,
            "Scan backlog full",
            "Too many files are waiting for a scan. Try again later.",
            RetryAfterSeconds);
    }
}
