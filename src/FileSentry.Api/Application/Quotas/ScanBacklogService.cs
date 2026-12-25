using System.Data;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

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

    // Applies to one transaction. Only index scans stop reading at the limit; with missing or old
    // statistics PostgreSQL could otherwise read the whole backlog or table first. The timeout ends a
    // transaction whose process stopped between the check and the commit, so that it cannot block the
    // uploads of all owners.
    private const string SettingsSql =
        "SELECT set_config('enable_seqscan', 'off', true), set_config('enable_bitmapscan', 'off', true), "
        + "set_config('idle_in_transaction_session_timeout', '10s', true)";

    private static readonly string FitsSql = $"SELECT NOT EXISTS ({SelectWaitingFiles("1")} OFFSET $1)";

    // Every upload that holds the shared lock uses one connection of the server. As long as this many
    // places stay free, all of them can commit without passing the limit.
    private static readonly string FarBelowLimitSql = $"""
        SELECT current_setting('max_connections')::int < $1 AND NOT EXISTS (
            {SelectWaitingFiles("1")} OFFSET GREATEST($1 - current_setting('max_connections')::int, 0))
        """;

    private const string SharedLockSql = """
        SELECT pg_advisory_xact_lock_shared($1) WHERE current_setting('max_connections')::int < $2
        """;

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
            if (_limit != 0
                && (reservation.Position > _limit
                    || !await FitsBeforeBodyAsync(_limit - reservation.Position, cancellationToken)))
            {
                throw BacklogFull(correlationId);
            }

            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    // The authoritative check, valid across owners and processes. Call it after the upload's own
    // record was inserted and directly before the commit, as the last lock of the transaction.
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

        // Far below the limit, uploads share the lock and commit at the same time. After the last
        // successful count, only uploads that already hold the shared lock can still commit.
        await using (NpgsqlBatch shared = CreateSharedCheck(_limit))
        {
            if (await ExecuteAsync(shared, transaction, cancellationToken))
            {
                return;
            }
        }

        // Close to the limit, uploads count and commit one after the other. The savepoint gives the
        // shared lock back first: two uploads that kept it would wait for each other forever.
        await using NpgsqlBatch exclusive = CreateExclusiveCheck(_limit);
        if (!await ExecuteAsync(exclusive, transaction, cancellationToken))
        {
            throw BacklogFull(correlationId);
        }
    }

    // Each batch needs one round trip, and one more on its first use of a connection. PostgreSQL plans
    // and runs its statements one after the other, so a count uses the settings, and a snapshot from
    // after the lock was granted. The last statement returns whether the upload fits. Public for the
    // test of the query plans.
    public static NpgsqlBatch CreateEarlyCheck(int maximumWaitingFiles) => CreateBatch(
        (SettingsSql, []),
        (FitsSql, [(long)maximumWaitingFiles]));

    // The upload's own record is counted in the next two, so the limit itself is allowed.
    public static NpgsqlBatch CreateSharedCheck(int limit) => CreateBatch(
        (SettingsSql, []),
        ("SAVEPOINT scan_backlog", []),
        (SharedLockSql, [StorageLockKeys.ScanBacklogKey, limit]),
        (FarBelowLimitSql, [limit]));

    public static NpgsqlBatch CreateExclusiveCheck(int limit) => CreateBatch(
        ("ROLLBACK TO SAVEPOINT scan_backlog", []),
        ("SELECT pg_advisory_xact_lock($1)", [StorageLockKeys.ScanBacklogKey]),
        (FitsSql, [(long)limit]));

    // The definition of a waiting file, as a query with one row for each. One statement, so a file that
    // changes its state meanwhile is counted exactly once. The three parts instead of one condition with
    // OR let PostgreSQL read the index entries one after the other and stop early. The order in the last
    // part selects the index that contains the planned time, so failed files without one are never read.
    internal static string SelectWaitingFiles(string column) => $"""
        SELECT {column} FROM (
            (SELECT {column} FROM "FileRecords" WHERE "Status" = 'PendingScan')
            UNION ALL
            (SELECT {column} FROM "FileRecords" WHERE "Status" = 'Scanning')
            UNION ALL
            (SELECT {column} FROM "FileRecords"
             WHERE "Status" = 'ScanFailed' AND "NextScanAttemptAtUtc" IS NOT NULL
             ORDER BY "NextScanAttemptAtUtc")
        ) AS waiting
        """;

    private static NpgsqlBatch CreateBatch(params (string Sql, object[] Values)[] statements)
    {
        var batch = new NpgsqlBatch();
        foreach ((string sql, object[] values) in statements)
        {
            var command = new NpgsqlBatchCommand(sql);
            foreach (object value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            batch.BatchCommands.Add(command);
        }

        return batch;
    }

    // Without an explicit transaction, a batch is one transaction of its own.
    private async Task<bool> FitsBeforeBodyAsync(int maximumWaitingFiles, CancellationToken cancellationToken)
    {
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using NpgsqlBatch batch = CreateEarlyCheck(maximumWaitingFiles);
            return await ExecuteAsync(batch, transaction: null, cancellationToken);
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }

    private async Task<bool> ExecuteAsync(
        NpgsqlBatch batch,
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        batch.Connection = (NpgsqlConnection)dbContext.Database.GetDbConnection();
        batch.Transaction = (NpgsqlTransaction?)transaction?.GetDbTransaction();
        // Every upload runs these statements, so PostgreSQL keeps them for the lifetime of the connection
        // instead of parsing and planning them each time. Every run still takes its own snapshot.
        await batch.PrepareAsync(cancellationToken);
        await using NpgsqlDataReader reader = await batch.ExecuteReaderAsync(cancellationToken);
        bool fits = false;
        do
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                // Only the last statement returns a boolean.
                fits = reader.GetValue(0) is true;
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return fits;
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
