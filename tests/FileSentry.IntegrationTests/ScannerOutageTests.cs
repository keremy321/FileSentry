using System.Net;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// Files must wait while ClamAV is unavailable, and everything that a file can cause must still count.
// The real client talks to a fake clamd over TCP. Most tests move a clock instead of waiting.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScannerOutageTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int MaximumAttempts = 3;

    // All attempts of a file, with their delays, need about 15 seconds.
    private static readonly TimeSpan LongOutage = TimeSpan.FromMinutes(20);

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly FakeClamd _clamd = new();

    public Task InitializeAsync() => _context.ResetAsync();

    public async Task DisposeAsync() => await _clamd.DisposeAsync();

    [Fact]
    public async Task OutageLongerThanAllRetries_FilesWaitAndThenGetTheirRealResult()
    {
        FileRecord retried = await _context.InsertWaitingAsync("clean after a real failure");
        var worker = new Worker(factory, _clamd);
        _clamd.Answer = _ => null;
        _clamd.Start();
        await worker.StepAsync();
        await AssertStateAsync(retried.Id, FileRecordStatus.ScanFailed, attempts: 1);
        await _clamd.StopAsync();
        _clamd.Answer = new FakeClamd().Answer;
        FileRecord clean = await _context.InsertWaitingAsync("clean");
        FileRecord infected = await _context.InsertWaitingAsync("infected");
        FileRecord deleted = await _context.InsertWaitingAsync("deleted by its owner");
        FileRecord promoted = await InsertScannedCleanAsync();

        for (TimeSpan elapsed = TimeSpan.Zero; elapsed < LongOutage; elapsed += ClamAvAvailability.MaximumRetryDelay)
        {
            await worker.StepAsync();
            worker.Time.Advance(ClamAvAvailability.MaximumRetryDelay);
        }

        Assert.False(worker.Availability.LastCheck!.IsAvailable);
        await AssertStateAsync(retried.Id, FileRecordStatus.PendingScan, attempts: 1);
        foreach (FileRecord waiting in new[] { clean, infected, deleted })
        {
            await AssertStateAsync(waiting.Id, FileRecordStatus.PendingScan, attempts: 0);
            Assert.True(File.Exists(_context.QuarantinePath(waiting.Id)));
            Assert.Equal(waiting.SizeBytes, await _context.GetChargedBytesAsync(waiting.OwnerId));
            Assert.Empty(await _context.LoadAuditsAsync(waiting.Id));
        }

        // A file that was already scanned needs no new scan. But it waited until ClamAV passed its self-test.
        await AssertStateAsync(promoted.Id, FileRecordStatus.Clean, attempts: 1);

        // The four waiting files are the whole backlog, and a delete frees a place.
        await using (WebApplicationFactory<Program> host = CreateHost(new()
        {
            ["ScanBacklog:MaximumWaitingFiles"] = "4"
        }))
        {
            using HttpClient client = _context.CreateClient(host);
            byte[] pdf = StorageMaintenanceTestContext.SizedPdf(256);
            using HttpResponseMessage rejected = await _context.UploadAsync(client, clean.OwnerId, pdf);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            using HttpResponseMessage download = await _context.SendAsync(
                client, HttpMethod.Get, $"/api/v1/files/{clean.Id}/download", clean.OwnerId);
            Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
            using HttpResponseMessage delete = await _context.SendAsync(
                client, HttpMethod.Delete, $"/api/v1/files/{deleted.Id}", deleted.OwnerId);
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            using HttpResponseMessage accepted = await _context.UploadAsync(client, clean.OwnerId, pdf);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        _clamd.Start();
        worker.Time.Advance(ClamAvAvailability.MaximumRetryDelay);
        while (await worker.StepAsync())
        {
        }

        await AssertStateAsync(retried.Id, FileRecordStatus.Clean, attempts: 2);
        await AssertStateAsync(clean.Id, FileRecordStatus.Clean, attempts: 1);
        await AssertStateAsync(infected.Id, FileRecordStatus.Infected, attempts: 1);
        await AssertStateAsync(deleted.Id, FileRecordStatus.Deleted, attempts: 0);
        Assert.DoesNotContain("deleted by its owner", _clamd.Scans);
    }

    [Fact]
    public async Task FileThatCrashesClamAvEachTime_UsesUpItsAttempts_AndOthersAreScanned()
    {
        FileRecord breaking = await _context.InsertWaitingAsync("breaks the scanner");
        FileRecord first = await _context.InsertWaitingAsync("clean 1");
        FileRecord second = await _context.InsertWaitingAsync("clean 2");
        var worker = new Worker(factory, _clamd);
        _clamd.Answer = content =>
            content.StartsWith("breaks", StringComparison.Ordinal) ? null : "stream: OK";

        // After each crash ClamAV is gone for a while, as during a restart.
        for (int crash = 1; crash <= MaximumAttempts; crash++)
        {
            _clamd.Start();
            worker.Time.Advance(TimeSpan.FromMinutes(1));
            while (_clamd.Scans.Count(IsBreaking) < crash)
            {
                Assert.True(await worker.StepAsync());
            }

            await _clamd.StopAsync();
            for (int step = 0; step < 10; step++)
            {
                await worker.StepAsync();
                worker.Time.Advance(TimeSpan.FromSeconds(15));
            }
        }

        _clamd.Start();
        worker.Time.Advance(TimeSpan.FromMinutes(10));
        while (await worker.StepAsync())
        {
        }

        FileRecord record = await AssertStateAsync(
            breaking.Id,
            FileRecordStatus.ScanFailed,
            attempts: MaximumAttempts);
        Assert.Null(record.NextScanAttemptAtUtc);
        Assert.Equal(ScanFailureCode.MalformedResponse, record.LastScanFailureCode);
        Assert.Equal(MaximumAttempts, _clamd.Scans.Count(IsBreaking));
        await AssertStateAsync(first.Id, FileRecordStatus.Clean, attempts: 1);
        await AssertStateAsync(second.Id, FileRecordStatus.Clean, attempts: 1);

        static bool IsBreaking(string content) => content.StartsWith("breaks", StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutageBetweenCheckAndScan_GivesTheClaimBackWithoutCountingIt()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        _clamd.Start();
        var client = new InterceptingClient(CreateClient(_clamd));
        client.BeforeScan = _clamd.StopAsync;
        var worker = new Worker(factory, client);

        Assert.False(await worker.StepAsync());

        Assert.Equal(1, client.ScanCalls);
        FileRecord waiting = await AssertStateAsync(file.Id, FileRecordStatus.PendingScan, attempts: 0);
        Assert.Null(waiting.ActiveScanAttemptId);
        Assert.Null(waiting.ScanningStartedAtUtc);
        Assert.False(worker.Availability.LastCheck!.IsAvailable);
        List<AuditEvent> audits = await _context.LoadAuditsAsync(file.Id);
        Assert.Equal([AuditEventType.ScanStarted, AuditEventType.ScanFailed], audits.Select(audit => audit.EventType));
        Assert.Equal(FileRecordStatus.Scanning, audits[1].PreviousStatus);
        Assert.Equal(FileRecordStatus.PendingScan, audits[1].NewStatus);
        Assert.Equal(ScanFailureCode.ScannerUnavailable, audits[1].FailureCode);

        client.BeforeScan = () => Task.CompletedTask;
        _clamd.Start();
        worker.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await worker.StepAsync());

        await AssertStateAsync(file.Id, FileRecordStatus.Clean, attempts: 1);
        Assert.Equal(
            [AuditEventType.ScanStarted, AuditEventType.ScanFailed, AuditEventType.ScanStarted, AuditEventType.ScanClean],
            (await _context.LoadAuditsAsync(file.Id)).Select(audit => audit.EventType));
    }

    // ClamAV also runs without its own signatures. It then answers everything, and calls every file harmless.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClamAvWithoutSignatures_FilesWaitUncounted_UntilItHasThem(bool lostAfterTheCheck)
    {
        const string version = "ClamAV 1.4.7";
        FileRecord file = await _context.InsertWaitingAsync("infected");
        _clamd.Answer = _ => "stream: OK";
        _clamd.Start();
        var client = new InterceptingClient(CreateClient(_clamd));
        if (lostAfterTheCheck)
        {
            client.BeforeScan = () => Task.FromResult(_clamd.Version = version);
        }
        else
        {
            _clamd.Version = version;
        }

        var worker = new Worker(factory, client);
        for (int check = 0; check < 5; check++)
        {
            Assert.False(await worker.StepAsync());
            Assert.False(worker.Availability.LastCheck!.IsAvailable);
            worker.Time.Advance(ClamAvAvailability.MaximumRetryDelay);
        }

        // Not again and again, because every try is written to the audit log.
        Assert.Equal(lostAfterTheCheck ? 1 : 0, client.ScanCalls);
        await AssertStateAsync(file.Id, FileRecordStatus.PendingScan, attempts: 0);

        client.BeforeScan = () => Task.CompletedTask;
        _clamd.Version = new FakeClamd().Version;
        _clamd.Answer = new FakeClamd().Answer;
        Assert.True(await worker.StepAsync());

        await AssertStateAsync(file.Id, FileRecordStatus.Infected, attempts: 1);
    }

    // ClamAV answers every check, but no scan reaches it. Without growing delays the file would be
    // claimed and given back at every poll.
    [Fact]
    public async Task ScansThatNeverReachClamAv_AreTriedWithGrowingDelays_AndStayUncounted()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        var client = new InterceptingClient(CreateClient(_clamd)) { PingAnswer = true };
        var worker = new Worker(factory, client);

        for (int second = 0; second < 60; second++)
        {
            await worker.StepAsync();
            worker.Time.Advance(TimeSpan.FromSeconds(1));
        }

        // At 0, 1, 3, 7, 15, 30, and 45 seconds.
        Assert.Equal(7, client.ScanCalls);
        await AssertStateAsync(file.Id, FileRecordStatus.PendingScan, attempts: 0);
    }

    [Fact]
    public async Task SecondProcess_ScansTheFileOnce_AfterTheFirstGaveItsClaimBack()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        _clamd.Start();
        var second = new Worker(factory, _clamd);
        await using var unreachable = new FakeClamd();
        var client = new InterceptingClient(CreateClient(unreachable))
        {
            PingAnswer = true,
            BeforeScan = async () => Assert.False(await second.StepAsync())
        };
        var first = new Worker(factory, client);

        Assert.False(await first.StepAsync());
        Assert.Empty(_clamd.Scans);
        Assert.True(await second.StepAsync());
        first.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await first.StepAsync());

        Assert.Equal(1, client.ScanCalls);
        Assert.Single(_clamd.Scans);
        await AssertStateAsync(file.Id, FileRecordStatus.Clean, attempts: 1);
    }

    [Fact]
    public async Task ClaimIsNotGivenBack_IfTheOwnerDeletedTheFileMeanwhile()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        using HttpClient http = _context.CreateClient();
        var client = new InterceptingClient(CreateClient(_clamd))
        {
            PingAnswer = true,
            BeforeScan = async () =>
            {
                using HttpResponseMessage response = await _context.SendAsync(
                    http, HttpMethod.Delete, $"/api/v1/files/{file.Id}", file.OwnerId);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }
        };

        Assert.False(await new Worker(factory, client).StepAsync());

        FileRecord record = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(FileRecordStatus.Deleted, record.Status);
        Assert.Equal(FileStorageState.Deleted, record.StorageState);
    }

    [Fact]
    public async Task HostStopsWhileAClaimIsGivenBack_TheFileStillWaits()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        using var stopping = new CancellationTokenSource();
        var client = new InterceptingClient(CreateClient(_clamd)) { PingAnswer = true };
        client.AfterScan = stopping.CancelAsync;

        Assert.False(await new Worker(factory, client).StepAsync(stopping.Token));

        await AssertStateAsync(file.Id, FileRecordStatus.PendingScan, attempts: 0);
    }

    // ClamAV accepts connections without an answer, as during a blocking reload, so the worker is
    // stopped in the middle of a check.
    [Fact]
    public async Task HostStopsWhileFilesWait_TheNextStartScansThem()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        _clamd.Silent = true;
        _clamd.Start();
        Dictionary<string, string?> configuration = new()
        {
            ["ScannerWorker:Enabled"] = "true",
            ["ScannerWorker:PollingIntervalMilliseconds"] = "100",
            ["ClamAV:Port"] = _clamd.Port.ToString(),
            ["ClamAV:TimeoutSeconds"] = "30"
        };
        await using (WebApplicationFactory<Program> host = CreateHost(configuration))
        {
            _ = host.Services;
            await StorageMaintenanceTestContext.WaitUntilAsync(() => _clamd.Pings == 1, "the worker checks ClamAV");
            Task stop = host.DisposeAsync().AsTask();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await AssertStateAsync(file.Id, FileRecordStatus.PendingScan, attempts: 0);

        _clamd.Silent = false;
        await using WebApplicationFactory<Program> next = CreateHost(configuration);
        _ = next.Services;
        await WaitForStatusAsync(file.Id, FileRecordStatus.Clean);
        await AssertStateAsync(file.Id, FileRecordStatus.Clean, attempts: 1);
        Assert.True(next.Services.GetRequiredService<ClamAvAvailability>().LastCheck!.IsAvailable);
    }

    [Fact]
    public async Task IdleWorker_ChecksAboutOncePerMinute_NotAtEveryPoll()
    {
        _clamd.Start();
        var worker = new Worker(factory, _clamd);

        for (int second = 0; second < 180; second++)
        {
            Assert.False(await worker.StepAsync());
            Assert.True(worker.Time.GetUtcNow() - worker.Availability.LastCheck!.CheckedAtUtc < TimeSpan.FromMinutes(1));
            worker.Time.Advance(TimeSpan.FromSeconds(1));
        }

        // At 0, 50, 100, and 150 seconds.
        Assert.Equal(4, _clamd.Pings);
    }

    [Fact]
    public async Task UnexpectedScannerException_IsLoggedWithoutMessageOrPath()
    {
        string secret = $"secret-{Guid.NewGuid():N}";
        FileRecord file = await _context.InsertWaitingAsync("clean");
        var client = new InterceptingClient(CreateClient(_clamd))
        {
            PingAnswer = true,
            BeforeScan = () => throw new PreparedException($"{secret} {_context.QuarantinePath(file.Id)}")
        };

        Assert.True(await new Worker(factory, client).StepAsync());

        await AssertStateAsync(file.Id, FileRecordStatus.ScanFailed, attempts: 1);
        AssertLoggedOnlyByType(secret);
    }

    [Fact]
    public async Task UnexpectedExceptionOfTheWorker_IsLoggedWithoutMessageOrPath()
    {
        string secret = $"secret-{Guid.NewGuid():N}";
        var client = new InterceptingClient(CreateClient(_clamd))
        {
            BeforePing = () => throw new PreparedException($"{secret} {factory.StorageRootPath}")
        };
        await using WebApplicationFactory<Program> host = CreateHost(
            new() { ["ScannerWorker:Enabled"] = "true" },
            services =>
            {
                services.RemoveAll<IClamAvClient>();
                services.AddSingleton<IClamAvClient>(client);
            });
        _ = host.Services;

        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => factory.LogMessages.Any(message =>
                message.Contains("worker iteration failed (PreparedException, error 4242)", StringComparison.Ordinal)),
            "the failure is logged");

        AssertLoggedOnlyByType(secret);
    }

    private void AssertLoggedOnlyByType(string secret)
    {
        Assert.Contains(factory.LogMessages, message =>
            message.Contains("(PreparedException, error 4242)", StringComparison.Ordinal));
        _context.AssertLogsContainNo(secret);
        Assert.DoesNotContain(factory.LoggedExceptions, logged =>
            logged.Exception.ToString().Contains(secret, StringComparison.Ordinal));
    }

    private async Task<FileRecord> AssertStateAsync(Guid fileId, FileRecordStatus status, int attempts)
    {
        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(status, record.Status);
        Assert.Equal(attempts, record.ScanAttemptCount);
        Assert.Equal(attempts, await _context.CountScanAttemptsAsync(fileId));
        return record;
    }

    private async Task WaitForStatusAsync(Guid fileId, FileRecordStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((await _context.LoadRecordAsync(fileId))!.Status != status)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    // A file whose scan completed as clean and that only waits for its promotion.
    private async Task<FileRecord> InsertScannedCleanAsync()
    {
        FileRecord record = await _context.InsertWaitingAsync("scanned before the outage");
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.Attach(record);
        record.Status = FileRecordStatus.Scanning;
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = record.CreatedAtUtc;
        record.ActiveScanAttemptId = Guid.NewGuid();
        dbContext.Add(new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = record.CreatedAtUtc,
            CompletedAtUtc = record.CreatedAtUtc,
            Result = ScanAttemptResult.Clean
        });
        await dbContext.SaveChangesAsync();
        return record;
    }

    private WebApplicationFactory<Program> CreateHost(
        Dictionary<string, string?> configuration,
        Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(configuration));
            builder.ConfigureServices(target => services?.Invoke(target));
        });

    private static ClamAvClient CreateClient(FakeClamd clamd) => new(Options.Create(new ClamAvOptions
    {
        Port = clamd.Port,
        TimeoutSeconds = 5,
        ScanTimeoutSeconds = 5
    }));

    // One process with its own view of ClamAV. A step does what the hosted worker does per iteration.
    private sealed class Worker(AuthenticationApiFactory factory, IClamAvClient client)
    {
        private ClamAvAvailability? _availability;

        public Worker(AuthenticationApiFactory factory, FakeClamd clamd)
            : this(factory, CreateClient(clamd))
        {
        }

        public ManualTime Time { get; } = new();

        public ClamAvAvailability Availability => _availability ??= new ClamAvAvailability(
            client,
            Time,
            new RepeatedWarningFilter(Time),
            factory.Services.GetRequiredService<ILogger<ClamAvAvailability>>());

        public async Task<bool> StepAsync(CancellationToken cancellationToken = default)
        {
            await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
            var workflow = ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
                scope.ServiceProvider,
                Options.Create(new ScannerWorkerOptions { MaximumAttempts = MaximumAttempts }),
                Time);
            var processor = ActivatorUtilities.CreateInstance<FileScanProcessor>(
                scope.ServiceProvider,
                workflow,
                client,
                Availability);
            await processor.PrepareDurableWorkAsync(cancellationToken);
            return await processor.ProcessNextAsync(cancellationToken);
        }
    }

    private sealed class InterceptingClient(IClamAvClient inner) : IClamAvClient
    {
        public bool? PingAnswer { get; init; }

        public Action BeforePing { get; init; } = () => { };

        public Func<Task> BeforeScan { get; set; } = () => Task.CompletedTask;

        public Func<Task> AfterScan { get; set; } = () => Task.CompletedTask;

        public int ScanCalls { get; private set; }

        public Task<bool> PingAsync(CancellationToken cancellationToken)
        {
            BeforePing();
            return PingAnswer is bool answer ? Task.FromResult(answer) : inner.PingAsync(cancellationToken);
        }

        public async Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
        {
            ScanCalls++;
            await BeforeScan();
            ClamAvScanResult result = await inner.ScanAsync(content, cancellationToken);
            await AfterScan();
            return result;
        }
    }

    private sealed class PreparedException : Exception
    {
        public PreparedException(string message)
            : base(message)
        {
            HResult = 4242;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.UtcTicks;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
