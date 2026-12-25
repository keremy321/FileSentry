using System.Data.Common;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.UnitTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// The real worker with its default settings and a clock that only the tests move. Uploads wake it, and
// everything else must happen on time without them.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScannerWakeUpTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    // The documented delay for a file that the worker was not told about.
    private static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly FakeClamd _clamd = new();
    private readonly TimerClock _clock = new();
    private readonly WorkerCommands _commands = new();
    private readonly SwitchableSpace _space = new();
    private WebApplicationFactory<Program> _host = null!;
    private FileScannerBackgroundService _worker = null!;

    public async Task InitializeAsync()
    {
        await _context.ResetAsync();
        _clamd.Start();
        _host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClamAV:Port"] = _clamd.Port.ToString(),
                ["ClamAV:TimeoutSeconds"] = "1"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStorageSpaceProbe>(_space);
                services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ScanWakeUpSignal>(provider, _clock));
                services.AddSingleton(provider => ActivatorUtilities.CreateInstance<ClamAvAvailability>(provider, _clock));
                services.AddScoped(provider =>
                {
                    _commands.Watch(provider.GetRequiredService<FileSentryDbContext>());
                    return ActivatorUtilities.CreateInstance<FileScanWorkflowService>(provider, _clock);
                });
                services.ConfigureDbContext<FileSentryDbContext>(options => options.AddInterceptors(_commands));
            });
        });
        _worker = CreateWorker();
    }

    public async Task DisposeAsync()
    {
        await _worker.StopAsync(default);
        _worker.Dispose();
        await _host.DisposeAsync();
        await _clamd.DisposeAsync();
    }

    [Fact]
    public async Task Upload_WhileTheWorkerIsIdle_IsScannedWithoutWaiting()
    {
        await StartAsync();

        for (int upload = 1; upload <= 3; upload++)
        {
            Guid fileId = await UploadAsync();
            await WaitForStatusAsync(fileId, FileRecordStatus.Clean);
            await WaitUntilIdleAsync();
        }

        Assert.Equal(3, _clamd.Scans.Count);
    }

    // Also the case of a second process, of a restored backup, and of a process that stops right after a commit.
    [Fact]
    public async Task FileWithoutASignal_WaitsNoLongerThanTheDocumentedDelay()
    {
        Assert.Equal(LongestDelay.TotalMilliseconds, new ScannerWorkerOptions().PollingIntervalMilliseconds);
        await StartAsync();
        FileRecord file = await _context.InsertWaitingAsync("clean");
        _clock.SetClock(_clock.GetUtcNow().AddDays(-1));

        await RunForAsync(LongestDelay - Millisecond);
        Assert.Equal(FileRecordStatus.PendingScan, await GetStatusAsync(file.Id));
        await RunForAsync(Millisecond);

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
    }

    // The worker looked and found nothing, but does not wait yet.
    [Fact]
    public async Task Upload_BetweenTheLastLookAndTheWait_IsNotMissed()
    {
        await StartAsync();
        Guid fileId = Guid.Empty;
        _commands.AfterNothingFound = async () => fileId = await UploadAsync();

        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());

        await StorageMaintenanceTestContext.WaitUntilAsync(() => fileId != Guid.Empty, "the file is uploaded");
        await WaitForStatusAsync(fileId, FileRecordStatus.Clean);
    }

    [Fact]
    public async Task Uploads_DuringAScan_AreScannedNext()
    {
        await StartAsync();
        using var scanning = new ManualResetEventSlim();
        using var uploaded = new ManualResetEventSlim();
        _clamd.Answer = _ =>
        {
            scanning.Set();
            uploaded.Wait(TimeSpan.FromSeconds(30));
            return "stream: OK";
        };
        List<Guid> files = [await UploadAsync()];
        Assert.True(scanning.Wait(TimeSpan.FromSeconds(30)));
        files.Add(await UploadAsync());
        files.Add(await UploadAsync());
        uploaded.Set();

        foreach (Guid fileId in files)
        {
            await WaitForStatusAsync(fileId, FileRecordStatus.Clean);
        }

        Assert.Equal(3, _clamd.Scans.Count);
    }

    [Fact]
    public async Task Uploads_WhileClamAvIsUnavailable_CauseNoChecksAndNoClaims()
    {
        await _clamd.StopAsync();
        await StartAsync();
        ClamAvCheck check = LastCheck!;
        Assert.False(check.IsAvailable);
        _commands.Clear();

        List<Guid> files = [];
        for (int upload = 0; upload < 5; upload++)
        {
            await StepAsync(async () => files.Add(await UploadAsync()));
        }

        Assert.Same(check, LastCheck);
        Assert.Equal(0, _commands.Count);
        foreach (Guid fileId in files)
        {
            Assert.Equal(FileRecordStatus.PendingScan, await GetStatusAsync(fileId));
            Assert.Equal(0, await _context.CountScanAttemptsAsync(fileId));
        }

        _clamd.Start();
        await RunForAsync(TimeSpan.FromSeconds(1));
        foreach (Guid fileId in files)
        {
            Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(fileId));
        }
    }

    // The worker must neither run in a fast loop meanwhile nor need a restart afterwards.
    [Fact]
    public async Task StorageThatIsNotVerified_IsAskedAgainAfterTheUsualDelay()
    {
        string marker = Path.Combine(factory.CleanRootPath, StorageMarker.FileName);
        byte[] content = await File.ReadAllBytesAsync(marker);
        FileRecord file = await _context.InsertWaitingAsync("clean");
        File.Delete(marker);
        try
        {
            await StartAsync();
            _commands.Clear();
            await RunForAsync(6 * LongestDelay);

            Assert.InRange(_commands.Count, 1, 40);
            Assert.Equal(FileRecordStatus.PendingScan, await GetStatusAsync(file.Id));
            Assert.Equal(0, await _context.CountScanAttemptsAsync(file.Id));
            // It waits as planned, so nothing says that it hangs.
            Assert.False(_host.Services.GetRequiredService<WorkerHealth>().Scanner.IsStalled);
        }
        finally
        {
            await File.WriteAllBytesAsync(marker, content);
        }

        await RunForAsync(LongestDelay);

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
    }

    [Fact]
    public async Task Retry_StartsAtItsPlannedTime()
    {
        _clamd.Answer = _ => null;
        await StartAsync();
        Guid fileId = await UploadAsync();
        await WaitForStatusAsync(fileId, FileRecordStatus.ScanFailed);
        await WaitUntilIdleAsync();
        _clamd.Answer = _ => "stream: OK";

        await RunForAsync(TimeSpan.FromSeconds(5) - Millisecond);
        Assert.Equal(FileRecordStatus.ScanFailed, await GetStatusAsync(fileId));
        await RunForAsync(2 * Millisecond);

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(fileId));
        Assert.Equal(2, await _context.CountScanAttemptsAsync(fileId));
    }

    [Fact]
    public async Task DeferredPromotion_ContinuesAtItsPlannedTime_WithoutAnotherScan()
    {
        await StartAsync();
        _space.Available = 0;
        DateTimeOffset scannedAt = _clock.GetUtcNow();
        FileRecord file = await _context.InsertWaitingAsync("clean");
        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());
        Assert.Equal(FileRecordStatus.Scanning, await GetStatusAsync(file.Id));

        // The delays start with 5 seconds and double the time since the scan.
        await RunForAsync(TimeSpan.FromSeconds(6));
        FileRecord deferred = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(FileRecordStatus.Scanning, deferred.Status);
        Assert.Equal(10, (deferred.NextScanAttemptAtUtc!.Value - scannedAt).TotalSeconds, tolerance: 0.1);
        _space.Available = long.MaxValue / 4;
        await RunForAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(FileRecordStatus.Scanning, await GetStatusAsync(file.Id));
        await RunForAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
        Assert.Single(_clamd.Scans);
    }

    // The time is no multiple of the polling interval, so looking once per interval is not enough.
    [Fact]
    public async Task ClaimOfAStoppedProcess_IsRecoveredWhenItsTimeIsOver()
    {
        FileRecord file = await InsertClaimedAsync(age: TimeSpan.FromSeconds(57), completed: false);
        await StartAsync();

        await RunForAsync(TimeSpan.FromSeconds(63) - Millisecond);
        Assert.Equal(FileRecordStatus.Scanning, await GetStatusAsync(file.Id));
        await RunForAsync(2 * Millisecond);
        FileRecord failed = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, failed.Status);
        Assert.Equal(ScanFailureCode.WorkerInterrupted, failed.LastScanFailureCode);

        await RunForAsync(TimeSpan.FromSeconds(5) + Millisecond);
        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
    }

    [Fact]
    public async Task InfectedBytesOfAStoppedProcess_AreRemovedByTheNextLook()
    {
        await StartAsync();
        FileRecord record = StorageMaintenanceTestContext.NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Infected,
            FileStorageState.Quarantine);
        StorageMaintenanceTestContext.WriteFile(_context.QuarantinePath(record.Id), record.SizeBytes);
        await _context.InsertAsync(record);

        await RunForAsync(LongestDelay);

        Assert.False(File.Exists(_context.QuarantinePath(record.Id)));
        Assert.Equal(FileStorageState.Deleted, (await _context.LoadRecordAsync(record.Id))!.StorageState);
    }

    [Fact]
    public async Task InfectedBytesThatCannotBeDeleted_AreTriedAgainAfterOneSecond()
    {
        await StartAsync();
        FileRecord file = await _context.InsertWaitingAsync("infected");
        string path = _context.QuarantinePath(file.Id);
        _clamd.Answer = _ =>
        {
            // A directory in its place cannot be deleted as a file. The scan has already read the bytes.
            File.Delete(path);
            Directory.CreateDirectory(path);
            return "stream: Test FOUND";
        };
        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());
        FileRecord infected = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(FileRecordStatus.Infected, infected.Status);
        Assert.Equal(FileStorageState.Quarantine, infected.StorageState);
        Directory.Delete(path);
        await File.WriteAllTextAsync(path, "infected");

        await RunForAsync(TimeSpan.FromSeconds(1));

        Assert.False(File.Exists(path));
        Assert.Equal(FileStorageState.Deleted, (await _context.LoadRecordAsync(file.Id))!.StorageState);
        Assert.Single(_clamd.Scans);
    }

    // Lowering the number of attempts needs a restart, and must take effect before the planned time.
    [Fact]
    public async Task PlannedAttemptThatIsNotAllowedAnymore_EndsAtTheStart()
    {
        FileRecord record = await _context.InsertWaitingAsync("clean");
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            dbContext.Attach(record);
            record.Status = FileRecordStatus.ScanFailed;
            record.ScanAttemptCount = new ScannerWorkerOptions().MaximumAttempts;
            record.NextScanAttemptAtUtc = _clock.GetUtcNow().AddHours(1);
            await dbContext.SaveChangesAsync();
        }

        await StartAsync();

        FileRecord failed = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, failed.Status);
        Assert.Null(failed.NextScanAttemptAtUtc);
    }

    [Fact]
    public async Task ErrorOfTheWorker_IsFollowedByARecoveryAfterOneSecond()
    {
        await StartAsync();
        _commands.FailOnce = "INSERT INTO \"ScanAttempts\"";
        Guid fileId = Guid.Empty;
        await StepAsync(async () => fileId = await UploadAsync());
        Assert.Equal(FileRecordStatus.PendingScan, await GetStatusAsync(fileId));
        // The claim failed and was rolled back. Another upload does not shorten the delay.
        Guid second = await UploadAsync();
        await Task.Delay(100);
        Assert.Equal(TimeSpan.FromSeconds(1), _clock.NextTimerIn);
        Assert.Empty(_clamd.Scans);

        await RunForAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(fileId));
        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(second));
    }

    // The result of ClamAV is stored, but the file is not finished.
    [Fact]
    public async Task ErrorAfterTheScan_IsFinishedAfterOneSecond_WithoutAnotherScan()
    {
        await StartAsync();
        FileRecord file = await _context.InsertWaitingAsync("clean");
        _clamd.Answer = _ =>
        {
            _commands.FailOnce = "INSERT INTO \"AuditEvents\"";
            return "stream: OK";
        };
        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());
        Assert.Null(_commands.FailOnce);
        Assert.Equal(FileRecordStatus.Scanning, await GetStatusAsync(file.Id));

        await RunForAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
        Assert.Equal(1, await _context.CountScanAttemptsAsync(file.Id));
        Assert.Single(_clamd.Scans);
    }

    // It runs at every look, so it must not become slower with the number of finished files.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueryForDueWork_UsesTheExistingIndexes(bool withStatistics)
    {
        const int Finished = 20_000;
        const int Infected = 2_000;
        await using DatabaseSession session = await _context.OpenSessionAsync();
        // Statistics of empty tables are as wrong as they can be.
        await session.ExecuteAsync("""VACUUM ANALYZE "FileRecords", "ScanAttempts";""");
        await StartAsync();
        string query = "EXPLAIN (ANALYZE, FORMAT JSON) " + _commands.QueryForDueWork!;
        await session.ExecuteAsync(
            """
            WITH files AS (
                INSERT INTO "FileRecords" ("Id", "OwnerId", "OriginalFileName", "StorageName", "StorageState",
                    "SizeBytes", "Sha256", "DetectedMediaType", "Status", "ScanAttemptCount", "ScanCompletedAtUtc",
                    "ScanningStartedAtUtc", "ActiveScanAttemptId", "NextScanAttemptAtUtc", "CreatedAtUtc")
                SELECT id, @owner, 'seed.pdf', replace(id::text, '-', '') || '.bin',
                    CASE status WHEN 'Clean' THEN 'Clean' WHEN 'Infected' THEN 'Deleted' ELSE 'Quarantine' END,
                    16, repeat('0', 64), 'application/pdf', status, 1, now(),
                    CASE status WHEN 'Scanning' THEN now() END,
                    CASE status WHEN 'Scanning' THEN id END,
                    CASE WHEN planned THEN now() + interval '1 hour' END, now()
                FROM (SELECT gen_random_uuid() AS id,
                          CASE WHEN n <= @finished - @infected THEN 'Clean'
                               WHEN n <= @finished THEN 'Infected'
                               WHEN n <= @finished + 1000 THEN 'ScanFailed'
                               ELSE 'Scanning' END AS status,
                          n > @finished AND n <= @finished + 100 AS planned
                      FROM generate_series(1, @finished + 1010) AS n) AS seeds
                RETURNING "Id")
            INSERT INTO "ScanAttempts" ("Id", "FileRecordId", "AttemptNumber", "StartedAtUtc", "Result", "IsRetryable")
            SELECT "Id", "Id", 1, now(), 'InProgress', false FROM files
            """,
            ("owner", await _context.CreateOwnerAsync()),
            ("finished", Finished),
            ("infected", Infected));
        if (withStatistics)
        {
            await session.ExecuteAsync("""ANALYZE "FileRecords", "ScanAttempts";""");
        }

        string plan = await session.ScalarAsync<string>(query, ("p0", TimeSpan.FromSeconds(120)));

        Assert.DoesNotContain("Seq Scan", plan, StringComparison.Ordinal);
        // The infected files, 10 scans with their attempts, and the first planned attempt.
        Assert.InRange(CountRowsRead(plan), Infected, Infected + 30);
    }

    [Fact]
    public async Task IdleWorker_SendsFewQueries()
    {
        await StartAsync();
        _commands.Clear();
        int waits = _clock.StartedTimers;

        await RunForAsync(TimeSpan.FromMinutes(1));

        // Two per interval. The check of ClamAV after 50 seconds is followed by an attempt to claim a file.
        Assert.InRange(_clock.StartedTimers - waits, 6, 8);
        Assert.InRange(_commands.Count, 6, 16);
    }

    // The recovery finds the file each time but cannot finish it.
    [Fact]
    public async Task DueFileWithALockedRow_DoesNotKeepTheWorkerBusy()
    {
        FileRecord file = await InsertClaimedAsync(age: TimeSpan.FromSeconds(5), completed: true);
        int waits;
        await using (DatabaseSession owner = await _context.OpenSessionAsync())
        {
            await owner.BeginAsync();
            await owner.ExecuteAsync(
                """SELECT 1 FROM "FileRecords" WHERE "Id" = @id FOR UPDATE""",
                ("id", file.Id));
            await StartAsync();
            waits = _clock.StartedTimers;
            await RunForAsync(TimeSpan.FromSeconds(10));
            Assert.InRange(_clock.StartedTimers - waits, 9, 12);
            Assert.Equal(FileRecordStatus.Scanning, await GetStatusAsync(file.Id));
        }

        await RunForAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
        Assert.Empty(_clamd.Scans);
    }

    [Fact]
    public async Task Backlog_NeedsNoRecoveryAndNoCheckForEachFile()
    {
        const int Files = 20;
        await StartAsync();
        List<FileRecord> files = [];
        for (int index = 0; index < Files; index++)
        {
            files.Add(await _context.InsertWaitingAsync($"clean {index}"));
        }

        _commands.Clear();
        int pings = _clamd.Pings;
        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());

        foreach (FileRecord file in files)
        {
            Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(file.Id));
        }

        // Eight for each file, one before the first, and one after the last.
        Assert.InRange(_commands.Count, Files, (8 * Files) + 2);
        Assert.Equal(1, _clamd.Pings - pings);
    }

    // The first scan succeeds, but nothing after it is answered.
    [Fact]
    public async Task ClamAvThatStopsAnsweringRightAfterAScan_GetsNoFurtherFile()
    {
        await StartAsync();
        FileRecord first = await _context.InsertWaitingAsync("clean 1");
        FileRecord second = await _context.InsertWaitingAsync("clean 2");
        _clamd.Answer = _ =>
        {
            _clamd.Silent = true;
            return "stream: OK";
        };

        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());

        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(first.Id));
        Assert.Equal(FileRecordStatus.PendingScan, await GetStatusAsync(second.Id));
        Assert.Empty(await _context.LoadAuditsAsync(second.Id));
        Assert.False(LastCheck!.IsAvailable);
    }

    [Fact]
    public async Task FailedScan_IsFollowedByACheckBeforeTheNextFile()
    {
        await StartAsync();
        await _context.InsertWaitingAsync("clean 1");
        await _context.InsertWaitingAsync("breaks");
        await _context.InsertWaitingAsync("clean 2");
        _clamd.Answer = content => content == "breaks" ? null : "stream: OK";
        int pings = _clamd.Pings;

        await StepAsync(() => _host.Services.GetRequiredService<ScanWakeUpSignal>().Set());

        Assert.Equal(["clean 1", "breaks", "clean 2"], _clamd.Scans);
        Assert.Equal(2, _clamd.Pings - pings);
    }

    [Fact]
    public async Task WaitingWorker_StopsAtOnce_AndTheNextOneContinues()
    {
        await StartAsync();

        await _worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(_clock.NextTimerIn);
        Guid fileId = await UploadAsync();
        _worker.Dispose();
        _worker = CreateWorker();
        await StartAsync();
        Assert.Equal(FileRecordStatus.Clean, await GetStatusAsync(fileId));
    }

    private ClamAvCheck? LastCheck => _host.Services.GetRequiredService<ClamAvAvailability>().LastCheck;

    private FileScannerBackgroundService CreateWorker() =>
        ActivatorUtilities.CreateInstance<FileScannerBackgroundService>(
            _host.Services,
            Options.Create(new ScannerWorkerOptions()),
            _clock);

    private Task StartAsync() => StepAsync(() => _worker.StartAsync(default));

    private Task WaitUntilIdleAsync() => StorageMaintenanceTestContext.WaitUntilAsync(
        () => _clock.NextTimerIn is not null,
        "the worker waits");

    // Does something that wakes the worker, and returns when it waits again.
    private async Task StepAsync(Func<Task> action)
    {
        int waits = _clock.StartedTimers;
        await action();
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => _clock.StartedTimers > waits && _clock.NextTimerIn is not null,
            "the worker waits again");
    }

    private Task StepAsync(Action action) => StepAsync(() =>
    {
        action();
        return Task.CompletedTask;
    });

    // Moves the clock from one wait of the worker to the next.
    private async Task RunForAsync(TimeSpan duration)
    {
        await WaitUntilIdleAsync();
        while (_clock.NextTimerIn is TimeSpan next && next <= duration)
        {
            await StepAsync(() => _clock.Advance(next));
            duration -= next;
        }

        _clock.Advance(duration);
    }

    private async Task<Guid> UploadAsync()
    {
        using HttpClient client = _context.CreateClient(_host);
        Guid ownerId = await _context.CreateOwnerAsync();
        using HttpResponseMessage response = await _context.UploadAsync(
            client,
            ownerId,
            StorageMaintenanceTestContext.SizedPdf(256));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .Where(record => record.OwnerId == ownerId)
            .Select(record => record.Id)
            .SingleAsync();
    }

    private async Task<FileRecordStatus> GetStatusAsync(Guid fileId) =>
        (await _context.LoadRecordAsync(fileId))!.Status;

    private async Task WaitForStatusAsync(Guid fileId, FileRecordStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await GetStatusAsync(fileId) != status)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static int CountRowsRead(string plan)
    {
        using JsonDocument document = JsonDocument.Parse(plan);
        return Count(document.RootElement[0].GetProperty("Plan"));

        static int Count(JsonElement node)
        {
            double rows = 0;
            if (node.TryGetProperty("Relation Name", out _))
            {
                rows = node.GetProperty("Actual Rows").GetDouble();
                foreach (string removed in new[] { "Rows Removed by Filter", "Rows Removed by Index Recheck" })
                {
                    rows += node.TryGetProperty(removed, out JsonElement count) ? count.GetDouble() : 0;
                }

                rows *= node.GetProperty("Actual Loops").GetDouble();
            }

            return (int)rows + (node.TryGetProperty("Plans", out JsonElement children)
                ? children.EnumerateArray().Sum(Count)
                : 0);
        }
    }

    // A file that another process claimed, and whose scan it may have completed as clean.
    private async Task<FileRecord> InsertClaimedAsync(TimeSpan age, bool completed)
    {
        FileRecord record = await _context.InsertWaitingAsync("clean");
        DateTimeOffset claimedAt = _clock.GetUtcNow() - age;
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.Attach(record);
        record.Status = FileRecordStatus.Scanning;
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = claimedAt;
        record.ActiveScanAttemptId = Guid.NewGuid();
        dbContext.Add(new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = claimedAt,
            CompletedAtUtc = completed ? claimedAt : null,
            Result = completed ? ScanAttemptResult.Clean : ScanAttemptResult.InProgress
        });
        await dbContext.SaveChangesAsync();
        return record;
    }

    private sealed class SwitchableSpace : IStorageSpaceProbe
    {
        public long Available { get; set; } = long.MaxValue / 4;

        public StorageSpace Read(string directoryPath) => new("shared", Available);
    }

    // Sees only the commands of the worker, not those of the uploads.
    private sealed class WorkerCommands : DbCommandInterceptor
    {
        private readonly ConditionalWeakTable<DbContext, object> _workerContexts = [];
        private int _count;

        public int Count => Volatile.Read(ref _count);

        // The next command with this text fails.
        public string? FailOnce { get; set; }

        // As it was sent last.
        public string? QueryForDueWork { get; private set; }

        // Runs once, after the worker looked for a file and found none.
        public Func<Task>? AfterNothingFound { get; set; }

        public void Clear() => Volatile.Write(ref _count, 0);

        public void Watch(DbContext workerContext) => _workerContexts.AddOrUpdate(workerContext, workerContext);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (AfterNothingFound is { } action
                && IsOfWorker(eventData)
                && command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                AfterNothingFound = null;
                await action();
            }

            return result;
        }

        private bool IsOfWorker(DbContextEventData eventData) =>
            eventData.Context is { } context && _workerContexts.TryGetValue(context, out _);

        private void Observe(DbCommand command, CommandEventData eventData)
        {
            if (!IsOfWorker(eventData))
            {
                return;
            }

            Interlocked.Increment(ref _count);
            if (command.CommandText.Contains("SELECT LEAST(", StringComparison.Ordinal))
            {
                QueryForDueWork = command.CommandText;
            }

            if (FailOnce is string text && command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                FailOnce = null;
                throw new InvalidOperationException("Prepared failure.");
            }
        }
    }
}
