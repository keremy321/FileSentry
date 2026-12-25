using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.Api.Persistence;
using FileSentry.UnitTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Npgsql;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The section "Scanning and workers" of docs/metrics.md, with a clock that only the tests move.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScanMetricsTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(61);

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly OtlpReceiver _receiver = new();
    private readonly FakeClamd _clamd = new();
    private readonly TimerClock _clock = new();

    public Task InitializeAsync()
    {
        _clamd.Start();
        return _context.ResetAsync();
    }

    public async Task DisposeAsync()
    {
        await _clamd.DisposeAsync();
        await _receiver.DisposeAsync();
        await _context.ResetAsync();
    }

    // ------------------------------------------------------------------ results

    [Fact]
    public async Task EachFinalResult_CountsOnce_WithTheTimeOfItsSteps()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        await _context.InsertWaitingAsync("clean");
        Assert.True(await ProcessNextAsync(host));
        Assert.Equal(
            [
                "scan.step.duration claim", "scan.step.duration scan", "scan.attempts clean",
                "scan.step.duration finalize", "scan.step.duration copy", "scan.files clean", "scan.time_to_result"
            ],
            metrics.Take());

        await _context.InsertWaitingAsync("infected");
        Assert.True(await ProcessNextAsync(host));
        Assert.Equal(
            [
                "scan.step.duration claim", "scan.step.duration scan", "scan.attempts infected",
                "scan.step.duration finalize", "scan.files infected", "scan.time_to_result"
            ],
            metrics.Take());

        // Nothing waits, so there is no step.
        Assert.False(await ProcessNextAsync(host));
        Assert.Equal(0, await PrepareAsync(host));
        Assert.Empty(metrics.Take());
    }

    // The clock moves only at these points: in each of the three commits, in the answer of ClamAV, and in
    // the promotion.
    [Fact]
    public async Task EachStep_HasItsOwnTime()
    {
        using WebApplicationFactory<Program> host = CreateHost(
            services => services.AddSingleton<StoredFilePromotionObserver>(step =>
            {
                if (step == StoredFilePromotionStep.OriginalUnneeded)
                {
                    _clock.Advance(TimeSpan.FromSeconds(4));
                }
            }),
            new SlowCommits(_clock, 1, 8, 16));
        using var metrics = new Recorder(host);
        _clamd.Answer = _ =>
        {
            _clock.Advance(TimeSpan.FromSeconds(2));
            return "stream: OK";
        };
        await _context.InsertWaitingAsync("clean");

        Assert.True(await ProcessNextAsync(host));

        Assert.Equal(["claim 1", "scan 2", "finalize 24", "copy 4"], metrics.TakeSteps());
    }

    [Theory]
    [InlineData(null, "malformed_response")]
    [InlineData("stream: leaked ERROR", "scanner_error")]
    public async Task RepeatedFailure_CountsEachAttempt_AndTheFileOnlyAtTheEnd(string? answer, string error)
    {
        _clamd.Answer = _ => answer;
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        FileRecord file = await _context.InsertWaitingAsync("breaks");

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            Assert.True(await ProcessNextAsync(host));
            Assert.Equal([$"scan.attempts failed {error}", "scan.retries"], metrics.TakeCounts());
            _clock.Advance(RetryDelay);
            Assert.Equal(1, await PrepareAsync(host));
        }

        Assert.True(await ProcessNextAsync(host));
        Assert.Equal(
            [$"scan.attempts failed {error}", "scan.files scan_failed", "scan.time_to_result"],
            metrics.TakeCounts());
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(file.Id))!.Status);
    }

    [Fact]
    public async Task FileThatWasNotSent_IsNoAttempt()
    {
        using WebApplicationFactory<Program> host = CreateHost(services =>
            services.AddSingleton<IClamAvClient, UnreachableClient>());
        using var metrics = new Recorder(host);
        await _context.InsertWaitingAsync("clean");

        Assert.False(await ProcessNextAsync(host));

        Assert.Equal(["scan.step.duration claim"], metrics.Take());
        Assert.Contains("scanner.available 0", metrics.ReadGauges());
    }

    // ------------------------------------------------------------------ lost connections

    // The connection is really gone when the worker commits the result of ClamAV (2) or the final result (3).
    // The recovery then repeats or finishes the scan. In the last case, the recovery also loses its connection
    // when it commits that the first attempt was interrupted.
    [Theory]
    [InlineData(new[] { 2 }, 2)]
    [InlineData(new[] { 3 }, 1)]
    [InlineData(new[] { 2, 3 }, 2)]
    public async Task ConnectionLostBeforeACommit_CountsTheFinalResultOnce(int[] commits, int scans)
    {
        var connection = new BreakingConnection(commits, afterCommit: false, _context.GetConnectionStringAsync);
        using WebApplicationFactory<Program> host = CreateHost(interceptors: connection);
        using var metrics = new Recorder(host);
        FileRecord file = await _context.InsertWaitingAsync("clean");

        await Assert.ThrowsAnyAsync<Exception>(() => ProcessNextAsync(host));
        Assert.Equal(1, connection.Losses);
        Assert.Empty(metrics.TakeCounts());
        if (commits.Length > 1)
        {
            _clock.Advance(2 * RetryDelay);
            await Assert.ThrowsAnyAsync<Exception>(() => PrepareAsync(host));
            Assert.Equal(2, connection.Losses);
            Assert.Empty(metrics.TakeCounts());
        }

        await FinishAsync(host, file);
        Assert.Equal(
            commits[0] == 2
                ? ["scan.attempts failed worker_interrupted", "scan.retries", "scan.attempts clean", "scan.files clean", "scan.time_to_result"]
                : ["scan.attempts clean", "scan.files clean", "scan.time_to_result"],
            metrics.TakeCounts());
        Assert.Equal(scans, _clamd.Scans.Count);
    }

    // The database stored the final result, but the worker does not know it. It is then missing in the
    // metrics, as documented, and never counts twice.
    [Fact]
    public async Task ConnectionLostAfterTheFinalCommit_NeverCountsTwice()
    {
        var connection = new BreakingConnection([3], afterCommit: true, _context.GetConnectionStringAsync);
        using WebApplicationFactory<Program> host = CreateHost(interceptors: connection);
        using var metrics = new Recorder(host);
        FileRecord file = await _context.InsertWaitingAsync("clean");

        await Assert.ThrowsAnyAsync<Exception>(() => ProcessNextAsync(host));
        Assert.Equal(1, connection.Losses);
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(file.Id))!.Status);
        await FinishAsync(host, file);

        Assert.Empty(metrics.TakeCounts());
    }

    // ------------------------------------------------------------------ waiting promotions

    [Theory]
    [InlineData("space", "low_space")]
    [InlineData("error 28", "low_space")]
    [InlineData("error 30", "not_writable")]
    [InlineData("error 13", "not_writable")]
    [InlineData("error 5", "unreadable")]
    [InlineData("flush", "flush_failed")]
    [InlineData("lock", "locked")]
    public async Task WaitingPromotion_CountsEachTryWithItsCause_AndTheAttemptOnlyAtTheEnd(string cause, string reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var problem = new StorageProblem { Cause = cause };
        using WebApplicationFactory<Program> host = CreateHost(services =>
        {
            services.AddSingleton<IStorageSpaceProbe>(problem);
            services.AddSingleton<StorageDisk>(new ProblemDisk(problem));
            services.AddSingleton<StoredFilePromotionObserver>(problem.Observe);
        });
        using var metrics = new Recorder(host);
        FileRecord file = await _context.InsertWaitingAsync("clean");

        Assert.True(await ProcessNextAsync(host));
        Assert.Equal([$"promotion.deferrals {reason}"], metrics.TakeCounts());
        _clock.Advance(RetryDelay);
        Assert.Equal(0, await PrepareAsync(host));
        Assert.Equal([$"promotion.deferrals {reason}"], metrics.TakeCounts());

        problem.Cause = null;
        await FinishAsync(host, file);
        Assert.Equal(["scan.attempts clean", "scan.files clean", "scan.time_to_result"], metrics.TakeCounts());
    }

    // ------------------------------------------------------------------ workers

    // The database does not answer the worker, but everything else.
    [Fact]
    public async Task ScannerThatHangs_IsVisible_WithoutAnyEffectOnHealthChecks()
    {
        bool hangs = false;
        var pause = new CommandPauseInterceptor(command =>
            Volatile.Read(ref hangs) && command.CommandText.Contains("SELECT LEAST(", StringComparison.Ordinal));
        using WebApplicationFactory<Program> host = CreateHost(interceptors: pause);
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        WorkerHealth health = host.Services.GetRequiredService<WorkerHealth>();
        using WorkerWatchdog watchdog = ActivatorUtilities.CreateInstance<WorkerWatchdog>(host.Services, _clock);
        await watchdog.StartAsync(default);
        using FileScannerBackgroundService worker = await StartWorkerAsync(host);
        await WaitUntilAsync(() => health.Scanner.Age == TimeSpan.Zero, "the worker started");
        await WaitUntilAsync(
            () => metrics.ReadGauges().Contains("scanner.available 1"), "the worker checked ClamAV");
        List<string> healthBefore = await ReadHealthAsync(client);
        int warnings = CountWarnings();
        try
        {
            // An idle worker looks again after 10 seconds.
            Volatile.Write(ref hangs, true);
            await WaitUntilAsync(
                () =>
                {
                    _clock.Advance(TimeSpan.FromSeconds(1));
                    return pause.Gate.Reached.IsCompleted;
                },
                "the worker hangs");

            // The next export already shows it, and after the limit the worker counts as stuck.
            _clock.Advance(TimeSpan.FromSeconds(30));
            Assert.True(health.Scanner.Age >= TimeSpan.FromSeconds(30));
            Assert.Contains("worker.stalled scanner 0", metrics.ReadGauges());
            Assert.Equal(warnings, CountWarnings());
            _clock.Advance(health.Scanner.Limit);
            Assert.Contains("worker.stalled scanner 1", metrics.ReadGauges());
            _clock.Advance(WorkerWatchdog.CheckInterval);
            _clock.Advance(WorkerWatchdog.CheckInterval);

            Assert.Equal(warnings + 1, CountWarnings());
            Assert.Equal(healthBefore, await ReadHealthAsync(client));
            Assert.All(healthBefore, answer => Assert.StartsWith("OK Healthy", answer));
        }
        finally
        {
            pause.Gate.Release();
        }

        await WaitUntilAsync(
            () => metrics.ReadGauges().Contains("worker.stalled scanner 0"), "the worker continues");
        await worker.StopAsync(default);
    }

    [Fact]
    public async Task ScannerThatWaitsForClamAv_IsNotStalled()
    {
        await _clamd.StopAsync();
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        using FileScannerBackgroundService worker = await StartWorkerAsync(host);
        await _context.InsertWaitingAsync("clean");

        // Much longer than the limit. The worker only waits, so its age stays 0.
        for (TimeSpan passed = TimeSpan.Zero; passed < TimeSpan.FromMinutes(8);)
        {
            await WaitUntilAsync(() => _clock.NextTimerIn is not null, "the worker waits");
            TimeSpan next = _clock.NextTimerIn!.Value;
            int waits = _clock.StartedTimers;
            // Directly before the end of the wait.
            _clock.Advance(next - TimeSpan.FromTicks(1));
            Assert.Contains("worker.progress.age scanner 0", metrics.ReadGauges());
            Assert.Contains("worker.stalled scanner 0", metrics.ReadGauges());
            Assert.Contains("scanner.available 0", metrics.ReadGauges());
            _clock.Advance(TimeSpan.FromTicks(1));
            await WaitUntilAsync(() => _clock.StartedTimers > waits, "the worker continued");
            passed += next;
        }

        await worker.StopAsync(default);
    }

    // Each file here needs almost the whole limit, so a batch takes much longer than that.
    [Fact]
    public async Task SlowFiles_AreProgress_InTheRecoveryAndBeforeEachScan()
    {
        var problem = new StorageProblem { Cause = "space" };
        WorkerHealth health = null!;
        TimeSpan slow = TimeSpan.Zero;
        var ages = new List<TimeSpan>();
        using WebApplicationFactory<Program> host = CreateHost(services =>
        {
            services.AddSingleton<IStorageSpaceProbe>(problem);
            services.AddSingleton<StoredFilePromotionObserver>(step =>
            {
                if (step == StoredFilePromotionStep.OriginalUnneeded)
                {
                    _clock.Advance(slow);
                    ages.Add(health.Scanner.Age!.Value);
                }
            });
        });
        health = host.Services.GetRequiredService<WorkerHealth>();
        slow = health.Scanner.Limit - TimeSpan.FromSeconds(1);
        _clamd.Answer = _ =>
        {
            _clock.Advance(slow);
            ages.Add(health.Scanner.Age!.Value);
            return "stream: OK";
        };
        for (int file = 0; file < 3; file++)
        {
            await _context.InsertWaitingAsync("clean");
            health.Scanner.Beat();
            _clock.Advance(slow);
            Assert.True(await ProcessNextAsync(host));
        }

        problem.Cause = null;
        _clock.Advance(RetryDelay);
        Assert.Equal(3, await PrepareAsync(host));

        Assert.Equal(Enumerable.Repeat(slow, 6), ages);
    }

    [Fact]
    public async Task DisabledWorkers_HaveNoSeries()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        await Task.WhenAll(host.Services.GetServices<IHostedService>()
            .OfType<BackgroundService>()
            .Where(service => service is FileScannerBackgroundService or StorageMaintenanceBackgroundService)
            .Select(service => service.ExecuteTask!));

        Assert.DoesNotContain(metrics.ReadGauges(), value =>
            value.StartsWith("worker.", StringComparison.Ordinal)
            || value.StartsWith("scanner.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MaintenanceRun_MayTakeItsTimeLimitAndOneMoreStep()
    {
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("pg_try_advisory_lock", StringComparison.Ordinal));
        using WebApplicationFactory<Program> host = CreateHost(interceptors: pause);
        using var metrics = new Recorder(host);
        using StorageMaintenanceBackgroundService worker =
            ActivatorUtilities.CreateInstance<StorageMaintenanceBackgroundService>(
                host.Services, Options.Create(new StorageMaintenanceOptions()), _clock);
        await worker.StartAsync(default);
        await WaitUntilAsync(() => _clock.NextTimerIn is not null, "the worker waits for its first run");
        Assert.Contains("worker.progress.age maintenance 0", metrics.ReadGauges());
        try
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            await pause.Gate.WaitUntilReachedAsync();
            _clock.Advance(TimeSpan.FromMinutes(60));
            Assert.Contains("worker.progress.age maintenance 3600", metrics.ReadGauges());
            Assert.Contains("worker.stalled maintenance 0", metrics.ReadGauges());
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Contains("worker.stalled maintenance 1", metrics.ReadGauges());
        }
        finally
        {
            pause.Gate.Release();
        }

        await WaitUntilAsync(() => _clock.NextTimerIn is not null, "the worker waits for its next run");
        Assert.Contains("worker.progress.age maintenance 0", metrics.ReadGauges());
        await worker.StopAsync(default);
    }

    // ------------------------------------------------------------------ export

    [Fact]
    public async Task ExportHasTheDocumentedMetrics_AndNothingAboutTheFiles()
    {
        List<FileRecord> files = [];
        var problem = new StorageProblem();
        using (WebApplicationFactory<Program> host = CreateHost(services =>
            services.AddSingleton<IStorageSpaceProbe>(problem)))
        {
            using FileScannerBackgroundService worker = await StartWorkerAsync(host);
            await WaitUntilAsync(() => _clock.NextTimerIn is not null, "the worker waits");
            await worker.StopAsync(default);
            _clamd.Answer = content => content == "breaks" ? "stream: leaked ERROR" : $"stream: {content}";
            foreach (string content in new[] { "OK", "Leaked.Virus-1 FOUND", "breaks" })
            {
                files.Add(await _context.InsertWaitingAsync(content));
                Assert.True(await ProcessNextAsync(host));
            }

            problem.Cause = "space";
            files.Add(await _context.InsertWaitingAsync("OK"));
            Assert.True(await ProcessNextAsync(host));
        }

        byte[] body = _receiver.Requests[^1].Body;
        List<OtlpMetrics.Point> points = [.. new OtlpMetrics(body).Points.Where(point =>
            new[] { "filesentry.scan", "filesentry.promotion", "filesentry.worker" }.Any(prefix =>
                point.Name.StartsWith(prefix, StringComparison.Ordinal)))];
        Assert.Equal(
            [
                "filesentry.promotion.deferrals, Counter, {deferral}, filesentry.promotion.reason=low_space",
                "filesentry.scan.attempts, Counter, {attempt}, error.type=scanner_error+filesentry.scan.outcome=failed",
                "filesentry.scan.attempts, Counter, {attempt}, filesentry.scan.outcome=clean",
                "filesentry.scan.attempts, Counter, {attempt}, filesentry.scan.outcome=infected",
                "filesentry.scan.files, Counter, {file}, filesentry.file.status=clean",
                "filesentry.scan.files, Counter, {file}, filesentry.file.status=infected",
                "filesentry.scan.retries, Counter, {retry}, ",
                "filesentry.scan.step.duration, Histogram, s, filesentry.scan.step=claim",
                "filesentry.scan.step.duration, Histogram, s, filesentry.scan.step=copy",
                "filesentry.scan.step.duration, Histogram, s, filesentry.scan.step=finalize",
                "filesentry.scan.step.duration, Histogram, s, filesentry.scan.step=scan",
                "filesentry.scan.time_to_result, Histogram, s, ",
                "filesentry.scanner.available, Gauge, {state}, ",
                "filesentry.worker.progress.age, Gauge, s, filesentry.worker=scanner",
                "filesentry.worker.stalled, Gauge, {state}, filesentry.worker=scanner"
            ],
            points.Select(point => $"{point.Name}, {point.Instrument}, {point.Unit}, "
                    + string.Join('+', point.Attributes
                        .OrderBy(attribute => attribute.Key, StringComparer.Ordinal)
                        .Select(attribute => $"{attribute.Key}={attribute.Value}")))
                .Order(StringComparer.Ordinal));
        Assert.All(points.Where(point => point.Instrument == "Counter"), point => Assert.Equal(1, point.Value));

        string text = Encoding.UTF8.GetString(body);
        string[] forbidden =
        [
            "leaked", "virus", "test-version", factory.StorageRootPath,
            .. files.SelectMany(file => new[]
            {
                file.Id.ToString(), file.Id.ToString("N"), file.OwnerId.ToString(), file.OwnerId.ToString("N"),
                file.Sha256, file.CorrelationId!, file.OriginalFileName
            })
        ];
        Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WithoutAnEndpoint_NothingIsMeasured_ButTheWatchdogRuns()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        Assert.Null(scope.ServiceProvider.GetService<ScanMetrics>());
        Assert.Single(factory.Services.GetServices<IHostedService>().OfType<WorkerWatchdog>());
    }

    // ------------------------------------------------------------------ helpers

    private WebApplicationFactory<Program> CreateHost(
        Action<IServiceCollection>? services = null,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Telemetry:Endpoint", _receiver.Endpoint);
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClamAV:Port"] = _clamd.Port.ToString(CultureInfo.InvariantCulture),
                ["ClamAV:TimeoutSeconds"] = "5"
            }));
            builder.ConfigureTestServices(target =>
            {
                UseClock<WorkerHealth>(target);
                UseClock<ScanWakeUpSignal>(target);
                UseClock<ClamAvAvailability>(target);
                UseClock<ScanMetrics>(target);
                target.AddScoped(provider =>
                    ActivatorUtilities.CreateInstance<FileScanWorkflowService>(provider, _clock));
                services?.Invoke(target);
                target.ConfigureDbContext<FileSentryDbContext>(options => options.AddInterceptors(interceptors));
            });
        });

    private void UseClock<T>(IServiceCollection services)
        where T : class =>
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<T>(provider, _clock));

    private async Task<FileScannerBackgroundService> StartWorkerAsync(WebApplicationFactory<Program> host)
    {
        var worker = ActivatorUtilities.CreateInstance<FileScannerBackgroundService>(
            host.Services, Options.Create(new ScannerWorkerOptions()), _clock);
        await worker.StartAsync(default);
        return worker;
    }

    private static async Task<bool> ProcessNextAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().ProcessNextAsync(default);
    }

    private static async Task<int> PrepareAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().PrepareDurableWorkAsync(default);
    }

    // What the worker does until the file is clean, and once more.
    private async Task FinishAsync(WebApplicationFactory<Program> host, FileRecord file)
    {
        for (int round = 0; round < 5; round++)
        {
            _clock.Advance(2 * RetryDelay);
            await PrepareAsync(host);
            await ProcessNextAsync(host);
        }

        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(file.Id))!.Status);
    }

    private static async Task<List<string>> ReadHealthAsync(HttpClient client)
    {
        var answers = new List<string>();
        foreach (string path in new[] { "/health/live", "/health/ready" })
        {
            using HttpResponseMessage response = await client.GetAsync(path);
            answers.Add($"{response.StatusCode} {await response.Content.ReadAsStringAsync()} {response.Content.Headers}");
        }

        return answers;
    }

    private int CountWarnings() => factory.LogMessages.Count(message =>
        message.StartsWith("The background worker scanner has made no progress for ", StringComparison.Ordinal));

    // Answers every check, but no scan reaches it.
    private sealed class UnreachableClient : IClamAvClient
    {
        public Task<bool> PingAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
            Task.FromResult(ClamAvScanResult.NotReached(ScanFailureCode.ScannerUnavailable));
    }

    // Each commit of the worker takes the next number of seconds.
    private sealed class SlowCommits(TimerClock clock, params int[] seconds) : DbTransactionInterceptor
    {
        private int _commits;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds[_commits++]));
            return ValueTask.FromResult(result);
        }
    }

    // Ends the connection of the worker on the server directly before the given commits, counted from the
    // claim, or loses the answers to them.
    private sealed class BreakingConnection(int[] commits, bool afterCommit, Func<Task<string>> getConnectionString)
        : DbTransactionInterceptor
    {
        private int _commits;

        public int Losses { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (commits.Contains(++_commits) && !afterCommit)
            {
                await BreakAsync((NpgsqlConnection)transaction.Connection!);
            }

            return result;
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (commits.Contains(_commits) && afterCommit)
            {
                Losses++;
                throw new NpgsqlException("Simulated lost acknowledgement.");
            }

            return Task.CompletedTask;
        }

        private async Task BreakAsync(NpgsqlConnection connection)
        {
            int process = connection.ProcessID;
            await using var other = new NpgsqlConnection(await getConnectionString());
            await other.OpenAsync();
            await using var command = new NpgsqlCommand($"SELECT pg_terminate_backend({process}, 5000)", other);
            Assert.True((bool)(await command.ExecuteScalarAsync())!);
            Losses++;
        }
    }

    private sealed class StorageProblem : IStorageSpaceProbe
    {
        // Null if there is no problem.
        public string? Cause { get; set; }

        public StorageSpace Read(string directoryPath) => new("shared", Cause == "space" ? 0 : long.MaxValue / 4);

        // As .NET reports it: missing permission has its own exception type.
        public void Observe(StoredFilePromotionStep step)
        {
            if (step == StoredFilePromotionStep.RemovingOriginal
                && Cause?.Split(' ') is ["error", string code])
            {
                var exception = new IOException("Simulated storage error.", int.Parse(code, CultureInfo.InvariantCulture));
                throw code == "13" ? new UnauthorizedAccessException("Simulated.", exception) : exception;
            }
        }
    }

    private sealed class ProblemDisk(StorageProblem problem) : StorageDisk
    {
        public override void Flush(SafeFileHandle handle)
        {
            if (problem.Cause == "flush")
            {
                throw new StorageFlushException(5);
            }

            base.Flush(handle);
        }

        public override int TryLock(SafeFileHandle handle) =>
            problem.Cause == "lock" ? LockIsHeld : base.TryLock(handle);
    }

    // Reads the metrics of one host. Listeners see the meters of all hosts in this process.
    private sealed class Recorder : IDisposable
    {
        private static readonly string[] Prefixes =
            ["filesentry.scan", "filesentry.promotion.", "filesentry.worker."];

        private readonly Lock _lock = new();
        private readonly MeterListener _listener = new();
        private readonly List<string> _values = [];
        private readonly List<string> _steps = [];
        private readonly List<string> _gauges = [];

        public Recorder(WebApplicationFactory<Program> host)
        {
            Meter meter = host.Services.GetRequiredService<FileSentryMeter>().Meter;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter
                    && Prefixes.Any(prefix => instrument.Name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        // The names and attributes since the last call. Each counter was increased by one.
        public List<string> Take()
        {
            lock (_lock)
            {
                List<string> values = [.. _values];
                _values.Clear();
                return values;
            }
        }

        // The steps since the last call, with their seconds.
        public List<string> TakeSteps()
        {
            lock (_lock)
            {
                List<string> steps = [.. _steps];
                _steps.Clear();
                return steps;
            }
        }

        public List<string> TakeCounts() =>
            [.. Take().Where(value => !value.StartsWith("scan.step.", StringComparison.Ordinal))];

        public List<string> ReadGauges()
        {
            lock (_lock)
            {
                _gauges.Clear();
                _listener.RecordObservableInstruments();
                return [.. _gauges];
            }
        }

        public void Dispose() => _listener.Dispose();

        private void Add(Instrument instrument, IFormattable value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string name = string.Join(' ', [
                instrument.Name["filesentry.".Length..],
                .. tags.ToArray().Select(tag => (string)tag.Value!)]);
            lock (_lock)
            {
                if (instrument.IsObservable)
                {
                    _gauges.Add($"{name} {value.ToString(null, CultureInfo.InvariantCulture)}");
                    return;
                }

                Assert.True(instrument is Histogram<double> || value is 1L, name);
                _values.Add(name);
                if (instrument.Name == "filesentry.scan.step.duration")
                {
                    _steps.Add($"{tags[0].Value} {value.ToString(null, CultureInfo.InvariantCulture)}");
                }
            }
        }
    }
}
