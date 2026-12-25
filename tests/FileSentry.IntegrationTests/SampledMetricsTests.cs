using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The background measurements of the backlog, the stored bytes, and the virus signatures, against real
// PostgreSQL. SignatureMonitorTests covers the answers of ClamAV and the times between the checks.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class SampledMetricsTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Fact]
    public async Task Samples_HaveTheNumbersOfTheDatabase()
    {
        using DatabaseSampler sampler = CreateSampler();
        await sampler.SampleAsync(default);
        Assert.Equal(new DatabaseSampler.BacklogSample(0, TimeSpan.Zero), sampler.Backlog.Value);
        Assert.Empty(sampler.Totals.Value!.Files);
        Assert.Equal(0, sampler.Totals.Value.UsedBytes);

        Guid[] owners = [await _context.CreateOwnerAsync(), await _context.CreateOwnerAsync()];
        DateTimeOffset now = DateTimeOffset.UtcNow;
        FileRecord retried = NewRecord(
            owners[1], FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 100, now.AddMinutes(-30));
        retried.NextScanAttemptAtUtc = now.AddMinutes(1);
        await _context.InsertAsync(
            NewRecord(owners[0], FileRecordStatus.PendingScan, FileStorageState.Quarantine, 1, now.AddMinutes(-10)),
            NewRecord(owners[0], FileRecordStatus.PendingScan, FileStorageState.Quarantine, 10, now.AddMinutes(-20)),
            retried,
            NewRecord(owners[1], FileRecordStatus.Scanning, FileStorageState.Quarantine, 1000, now),
            // These do not wait, and the last two have no bytes.
            NewRecord(owners[0], FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 10_000, now.AddDays(-1)),
            NewRecord(owners[1], FileRecordStatus.Clean, FileStorageState.Clean, 100_000, now.AddDays(-1)),
            NewRecord(owners[0], FileRecordStatus.Infected, FileStorageState.Deleted, 5, now.AddDays(-1)),
            NewRecord(owners[0], FileRecordStatus.Deleted, FileStorageState.Deleted, 5, now.AddDays(-1)));
        using DatabaseSampler next = CreateSampler();
        await next.SampleAsync(default);

        Assert.Equal(4, next.Backlog.Value!.Files);
        Assert.InRange(next.Backlog.Value.OldestAge!.Value, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(32));
        Assert.Equal(111_111, next.Totals.Value!.UsedBytes);
        Assert.Equal(
            new Dictionary<FileRecordStatus, long>
            {
                [FileRecordStatus.PendingScan] = 2,
                [FileRecordStatus.Scanning] = 1,
                [FileRecordStatus.Clean] = 1,
                [FileRecordStatus.Infected] = 1,
                [FileRecordStatus.ScanFailed] = 2,
                [FileRecordStatus.Deleted] = 1
            },
            next.Totals.Value.Files);

        // The first sampler reads the backlog every time, but the totals only once in ten minutes.
        await sampler.SampleAsync(default);
        Assert.Equal(4, sampler.Backlog.Value!.Files);
        Assert.Equal(0, sampler.Totals.Value!.UsedBytes);
    }

    // PostgreSQL itself ends the query, so nothing stays behind.
    [Fact]
    public async Task QueryThatDoesNotEnd_IsStopped_AndItsValuesDisappear()
    {
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((level, message) => logs.Enqueue((level, message))))));
        using DatabaseSampler sampler = CreateSampler(host);
        await sampler.SampleAsync(default);
        await using DatabaseSession blocker = await _context.OpenSessionAsync();
        await blocker.BeginAsync();
        await blocker.ExecuteAsync("""LOCK TABLE "FileRecords" IN ACCESS EXCLUSIVE MODE""");

        long start = Stopwatch.GetTimestamp();
        await sampler.SampleAsync(default);

        Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(9));
        Assert.Null(sampler.Backlog.Value);
        Assert.InRange(sampler.Backlog.Age, TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(1));
        Assert.Equal(0, await blocker.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE NOT granted"));
        Assert.Equal(
            "The backlog for the metrics could not be read from the database (PostgresException, error 57014).",
            Assert.Single(logs, entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains("for the metrics", StringComparison.Ordinal)).Message);

        await blocker.RollbackAsync();
        await sampler.SampleAsync(default);
        Assert.Equal(0, sampler.Backlog.Value!.Files);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queries_UseTheExistingIndexes_AndReadOnlyTheWaitingFilesForTheBacklog(bool withStatistics)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession session = await _context.OpenSessionAsync();
        // Statistics of an empty table are as wrong as they can be.
        await session.ExecuteAsync("""VACUUM ANALYZE "FileRecords";""");
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.Clean, 20_000);
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 2_000);
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 150, planned: true);
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.Scanning, 30);
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.PendingScan, 720);
        if (withStatistics)
        {
            await session.ExecuteAsync("""VACUUM ANALYZE "FileRecords";""");
        }

        Assert.Equal(900, ScanBacklogTests.CountEntriesRead(
            await ExplainLastAsync(DatabaseSampler.CreateBacklogQuery())));

        // The last statement is explained, so the first of the two queries needs a batch without the second.
        NpgsqlBatch files = DatabaseSampler.CreateTotalsQuery();
        files.BatchCommands.RemoveAt(2);
        foreach (string plan in new[]
        {
            await ExplainLastAsync(files), await ExplainLastAsync(DatabaseSampler.CreateTotalsQuery())
        })
        {
            Assert.Contains("\"Index Only Scan\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("Gather", plan, StringComparison.Ordinal);
            using JsonDocument document = JsonDocument.Parse(plan);
            Assert.InRange(
                document.RootElement[0].GetProperty("Plan").GetProperty("Actual Rows").GetDouble(), 1, 6);
        }

        async Task<string> ExplainLastAsync(NpgsqlBatch batch)
        {
            await using (batch)
            {
                batch.BatchCommands[^1].CommandText =
                    "EXPLAIN (ANALYZE, FORMAT JSON) " + batch.BatchCommands[^1].CommandText;
                return await session.LastValueAsync(batch);
            }
        }
    }

    // Possible without a backlog limit. The cost of a measurement stays bounded.
    [Fact]
    public async Task HugeBacklog_IsNotReadCompletely_AndItsAgeIsUnknown()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession session = await _context.OpenSessionAsync();
        await ScanBacklogTests.SeedManyAsync(session, ownerId, FileRecordStatus.PendingScan, 100_010);
        using DatabaseSampler sampler = CreateSampler();

        await sampler.SampleAsync(default);

        Assert.Equal(new DatabaseSampler.BacklogSample(100_001, null), sampler.Backlog.Value);
    }

    // Old signatures only cause a warning: the file is scanned, and the API stays ready. Telemetry is off.
    [Fact]
    public async Task OldSignatures_ChangeNeitherScansNorReadiness()
    {
        await using var clamd = new FakeClamd { Version = "ClamAV 1.4.7/20000/Thu Jan  1 00:00:00 2015" };
        clamd.Start();
        var warnings = new ConcurrentQueue<string>();
        FileRecord file = await _context.InsertWaitingAsync("clean");
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClamAV:Port"] = clamd.Port.ToString(CultureInfo.InvariantCulture),
                ["ScannerWorker:Enabled"] = "true"
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((level, message) =>
                {
                    if (level >= LogLevel.Warning && message.Contains("signatures", StringComparison.Ordinal))
                    {
                        warnings.Enqueue(message);
                    }
                })));
        });
        Assert.Null(host.Services.GetService<DatabaseSampler>());
        Assert.Null(host.Services.GetService<SampledMetrics>());

        await host.Services.GetRequiredService<SignatureMonitor>().CheckAsync(default);

        Assert.StartsWith("The virus signatures are ", Assert.Single(warnings), StringComparison.Ordinal);
        using HttpClient client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((await _context.LoadRecordAsync(file.Id))!.Status != FileRecordStatus.Clean)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    // The own process proves what is really sent. The signatures come 10 seconds after the start.
    [Fact]
    public async Task ExportedMetrics_HaveTheDocumentedNames_AndNameNothingStored()
    {
        FileRecord[] files = [await _context.InsertWaitingAsync("first"), await _context.InsertWaitingAsync("second")];
        DateTimeOffset builtAt = DateTimeOffset.UtcNow.AddDays(-2);
        await using var clamd = new FakeClamd
        {
            Version = "ClamAV 9.8.7-engine/28221/"
                + builtAt.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)
        };
        clamd.Start();
        await using var receiver = new OtlpReceiver();
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
        {
            ["ClamAV__Port"] = clamd.Port.ToString(CultureInfo.InvariantCulture),
            ["Telemetry__Endpoint"] = receiver.Endpoint,
            ["Telemetry__IntervalSeconds"] = "1"
        });
        await using ApiProcess _ = api;
        client.Dispose();
        await WaitUntilAsync(
            () => receiver.Requests.Any(request => new OtlpMetrics(request.Body).Points.Any(
                point => point.Name == "filesentry.signatures.version")),
            "the signatures were exported",
            () => api.Output);
        await api.StopAsync();

        byte[] body = receiver.Requests[^1].Body;
        OtlpMetrics.Point[] points = [.. new OtlpMetrics(body).Points.Where(point => new[]
        {
            "filesentry.files", "filesentry.storage.used"
        }.Contains(point.Name)
            || point.Name.StartsWith("filesentry.backlog.", StringComparison.Ordinal)
            || point.Name.StartsWith("filesentry.signatures.", StringComparison.Ordinal)
            || point.Name.StartsWith("filesentry.sample.", StringComparison.Ordinal))];
        Assert.Equal(
            [
                "backlog.files, Gauge, {file}, ",
                "backlog.limit, Gauge, {file}, ",
                "backlog.oldest.age, Gauge, s, ",
                "files, Gauge, {file}, clean",
                "files, Gauge, {file}, deleted",
                "files, Gauge, {file}, infected",
                "files, Gauge, {file}, pending_scan",
                "files, Gauge, {file}, scan_failed",
                "files, Gauge, {file}, scanning",
                "sample.age, Gauge, s, backlog",
                "sample.age, Gauge, s, signatures",
                "sample.age, Gauge, s, totals",
                "signatures.age, Gauge, s, ",
                "signatures.version, Gauge, {version}, ",
                "storage.used, Gauge, By, "
            ],
            points.Select(point => $"{point.Name["filesentry.".Length..]}, {point.Instrument}, {point.Unit}, "
                    + string.Join('+', point.Attributes.Values))
                .Order(StringComparer.Ordinal));
        Assert.Equal(2, Value("filesentry.backlog.files"));
        Assert.Equal(1000, Value("filesentry.backlog.limit"));
        Assert.Equal(files.Sum(file => file.SizeBytes), Value("filesentry.storage.used"));
        Assert.Equal(28221, Value("filesentry.signatures.version"));
        Assert.InRange(
            Value("filesentry.signatures.age"),
            TimeSpan.FromDays(2).TotalSeconds,
            TimeSpan.FromDays(2).TotalSeconds + 120);

        string text = Encoding.UTF8.GetString(body);
        string[] forbidden =
        [
            "9.8.7", "engine", .. files.SelectMany(file => new[]
            {
                file.Id.ToString(), file.Id.ToString("N"), file.OwnerId.ToString(), file.OriginalFileName
            })
        ];
        Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));

        double Value(string name) => points.Single(point => point.Name == name).Value;
    }

    private DatabaseSampler CreateSampler(WebApplicationFactory<Program>? host = null) =>
        ActivatorUtilities.CreateInstance<DatabaseSampler>((host ?? factory).Services);
}
