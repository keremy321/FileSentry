using System.Data.Common;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.Api.Infrastructure.Telemetry;

// Reads the numbers of files and bytes in the background, only for the metrics. Registered only if
// they are exported. Uploads never use these values: their limits have own, exact checks.
public sealed class DatabaseSampler(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<DatabaseSampler> logger) : BackgroundService
{
    public static readonly TimeSpan BacklogInterval = TimeSpan.FromMinutes(1);

    // The totals read an index entry of every file, also of deleted ones.
    public static readonly TimeSpan TotalsInterval = TimeSpan.FromMinutes(10);

    // The largest backlog that can be configured. Without a limit there can be more waiting files.
    private const int MaximumWaitingFilesRead = ScanBacklogOptions.LargestMaximumWaitingFiles + 1;

    // Applies to one transaction. PostgreSQL ends a statement that takes too long, also if the API does
    // not run anymore. Statistics that are missing or old must not lead to a scan of the whole table.
    private const string SettingsSql =
        "SELECT set_config('statement_timeout', '5s', true), set_config('enable_seqscan', 'off', true), "
        + "set_config('enable_bitmapscan', 'off', true), set_config('max_parallel_workers_per_gather', '0', true)";

    // If PostgreSQL does not answer at all.
    private const int CommandTimeoutSeconds = 10;

    private static readonly string BacklogSql = $"""
        SELECT count(*)::int, min("CreatedAtUtc")
        FROM ({ScanBacklogService.SelectWaitingFiles("\"CreatedAtUtc\"")} LIMIT {MaximumWaitingFilesRead}) AS read
        """;

    private const string FilesByStatusSql = """SELECT "Status", count(*) FROM "FileRecords" GROUP BY "Status" """;

    // Charged like in StorageQuotaService, but for all owners.
    private const string UsedBytesSql = """
        SELECT coalesce(sum("SizeBytes"), 0)::bigint FROM "FileRecords" WHERE "StorageState" <> 'Deleted'
        """;

    private long? _lastTotalsAt;

    public BackgroundSample<BacklogSample> Backlog { get; } = new(timeProvider, 3 * BacklogInterval);

    public BackgroundSample<TotalsSample> Totals { get; } = new(timeProvider, 2 * TotalsInterval);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            await SampleAsync(stoppingToken);
            await Task.Delay(BacklogInterval, timeProvider, stoppingToken);
        }
    }

    public async Task SampleAsync(CancellationToken cancellationToken)
    {
        await MeasureAsync(Backlog, "backlog", CreateBacklogQuery, ReadBacklogAsync, cancellationToken);
        if (_lastTotalsAt is not { } last || timeProvider.GetElapsedTime(last) >= TotalsInterval)
        {
            // Also after a failure, so that a query that is too slow does not run more often.
            _lastTotalsAt = timeProvider.GetTimestamp();
            await MeasureAsync(Totals, "totals", CreateTotalsQuery, ReadTotalsAsync, cancellationToken);
        }
    }

    // Each batch is one round trip and one transaction. Public for the test of the query plans.
    public static NpgsqlBatch CreateBacklogQuery() => CreateBatch(BacklogSql);

    public static NpgsqlBatch CreateTotalsQuery() => CreateBatch(FilesByStatusSql, UsedBytesSql);

    private static NpgsqlBatch CreateBatch(params string[] queries)
    {
        var batch = new NpgsqlBatch { Timeout = CommandTimeoutSeconds };
        batch.BatchCommands.Add(new NpgsqlBatchCommand(SettingsSql));
        foreach (string query in queries)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(query));
        }

        return batch;
    }

    private async Task MeasureAsync<T>(
        BackgroundSample<T> sample,
        string name,
        Func<NpgsqlBatch> createQuery,
        Func<NpgsqlDataReader, CancellationToken, Task<T>> readAsync,
        CancellationToken cancellationToken)
        where T : class
    {
        long timestamp = timeProvider.GetTimestamp();
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
            await using NpgsqlBatch batch = createQuery();
            batch.Connection = (NpgsqlConnection)dbContext.Database.GetDbConnection();
            await using NpgsqlDataReader reader = await batch.ExecuteReaderAsync(cancellationToken);
            await reader.NextResultAsync(cancellationToken);
            sample.Succeed(await readAsync(reader, cancellationToken), timestamp);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            sample.Fail();
            // Only the type and the code, because messages can name the database.
            logger.Log(
                warningFilter.GetLevel($"sample-{name}", LogLevel.Warning, LogLevel.Debug),
                "The {Sample} for the metrics could not be read from the database ({ExceptionType}, error {ErrorCode}).",
                name,
                exception.GetType().Name,
                (exception.GetBaseException() as DbException)?.SqlState ?? "unknown");
        }
    }

    private async Task<BacklogSample> ReadBacklogAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        await reader.ReadAsync(cancellationToken);
        int files = reader.GetInt32(0);
        if (files == MaximumWaitingFilesRead)
        {
            // The oldest file can be one that was not read.
            return new BacklogSample(files, null);
        }

        TimeSpan oldestAge = files == 0
            ? TimeSpan.Zero
            : timeProvider.GetUtcNow() - reader.GetFieldValue<DateTimeOffset>(1);
        return new BacklogSample(files, oldestAge > TimeSpan.Zero ? oldestAge : TimeSpan.Zero);
    }

    private static async Task<TotalsSample> ReadTotalsAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var files = new Dictionary<FileRecordStatus, long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            files[Enum.Parse<FileRecordStatus>(reader.GetString(0))] = reader.GetInt64(1);
        }

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new TotalsSample(files, reader.GetInt64(0));
    }

    // The age is unknown if there are more waiting files than one measurement reads.
    public sealed record BacklogSample(int Files, TimeSpan? OldestAge);

    public sealed record TotalsSample(IReadOnlyDictionary<FileRecordStatus, long> Files, long UsedBytes);
}
