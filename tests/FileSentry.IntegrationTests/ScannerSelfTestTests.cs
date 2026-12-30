using System.Diagnostics;
using System.Net;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FileSentry.IntegrationTests;

// The complete API with its worker and a fake clamd that gives wrong answers. RealClamAvSelfTestTests has a real one.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScannerSelfTestTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly FakeClamd _clamd = new();

    public Task InitializeAsync() => _context.ResetAsync();

    public async Task DisposeAsync() => await _clamd.DisposeAsync();

    [Fact]
    public async Task WrongClamAvAtTheStart_FilesWaitUncounted_AndAreScannedAfterTheRepair()
    {
        FileRecord clean = await _context.InsertWaitingAsync("clean");
        FileRecord infected = await _context.InsertWaitingAsync("infected");
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        Assert.IsType<SelfTestedClamAvClient>(host.Services.GetRequiredService<IClamAvClient>());
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => _clamd.SelfTests >= 2, "the test was repeated");

        Assert.True(selfTest.HasFailed);
        using HttpClient client = host.CreateClient();
        using (HttpResponseMessage ready = await client.GetAsync("/health/ready"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Empty(_clamd.Scans);
        foreach (FileRecord file in new[] { clean, infected })
        {
            FileRecord waiting = (await _context.LoadRecordAsync(file.Id))!;
            Assert.Equal(FileRecordStatus.PendingScan, waiting.Status);
            Assert.Equal(0, waiting.ScanAttemptCount);
            Assert.True(File.Exists(_context.QuarantinePath(file.Id)));
        }

        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        await WaitForStatusAsync(clean.Id, FileRecordStatus.Clean);
        await WaitForStatusAsync(infected.Id, FileRecordStatus.Infected);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(clean.Id));
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => client.GetAsync("/health/ready").GetAwaiter().GetResult().StatusCode == HttpStatusCode.OK,
            "the repair shows");
    }

    // Nothing noticed the wrong setting before the file. The idle worker would test only every five minutes.
    [Fact]
    public async Task WrongClamAvFoundByAFileAfterAPause_IsNoticedBeforeTheClaim()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => selfTest.HasValidPass, "ClamAV passed");
        _clamd.SelfTestAnswer = _ => "stream: OK";
        await Task.Delay(ClamAvSelfTest.MaximumSilence + TimeSpan.FromMilliseconds(100));
        Assert.False(selfTest.HasFailed);

        FileRecord file = await _context.InsertWaitingAsync("clean");
        await StorageMaintenanceTestContext.WaitUntilAsync(() => _clamd.SelfTests >= 3, "the test was repeated");

        Assert.Empty(_clamd.Scans);
        Assert.Empty(await _context.LoadAuditsAsync(file.Id));
        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        await WaitForStatusAsync(file.Id, FileRecordStatus.Clean);
    }

    // ClamAV was wrong at some time after the scan, so it can have been wrong about this file too.
    [Fact]
    public async Task FailedTestBetweenScanAndPromotion_TheFileIsScannedAgain()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        // The scanner said OK, and the promotion waits until later.
        FileRecord file = await InsertScannedCleanAsync("infected", DateTimeOffset.UtcNow.AddHours(1));

        await FailOnceAndMakeDueAsync(host, file);

        await WaitForStatusAsync(file.Id, FileRecordStatus.Infected);

        Assert.Equal(["infected"], _clamd.Scans);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(file.Id));
        List<AuditEvent> audits = await _context.LoadAuditsAsync(file.Id);
        Assert.Equal(
            [AuditEventType.ScanFailed, AuditEventType.ScanStarted, AuditEventType.MalwareDetected],
            audits.Select(audit => audit.EventType));
        Assert.Equal(ScanFailureCode.ScannerUnavailable, audits[0].FailureCode);
    }

    // An interrupted promotion removed the original, but the record was not committed. The file cannot be scanned again.
    [Fact]
    public async Task FailedTestAfterTheOriginalWasRemoved_NeverEndsWithClean()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        FileRecord file = await InsertScannedCleanAsync("infected", DateTimeOffset.UtcNow.AddHours(1));
        File.Move(_context.QuarantinePath(file.Id), _context.CleanPath(file.Id));

        await FailOnceAndMakeDueAsync(host, file);

        await WaitForStatusAsync(file.Id, FileRecordStatus.ScanFailed);
        FileRecord failed = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(ScanFailureCode.ScannerUnavailable, failed.LastScanFailureCode);
        Assert.Null(failed.NextScanAttemptAtUtc);
        Assert.Empty(_clamd.Scans);
    }

    // The original could come back, so the file waits instead of using the copy in clean storage.
    [Fact]
    public async Task FailedTestWhileTheOriginalCannotBeUsed_TheFileWaits()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        FileRecord file = await InsertScannedCleanAsync("infected", DateTimeOffset.UtcNow.AddHours(1));
        string quarantinePath = _context.QuarantinePath(file.Id);
        File.Move(quarantinePath, _context.CleanPath(file.Id));
        await File.WriteAllTextAsync(quarantinePath, "other size");

        await FailOnceAndMakeDueAsync(host, file);

        // The time of the next try shows that the worker looked at the file.
        FileRecord waiting = file;
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => (waiting = _context.LoadRecordAsync(file.Id).GetAwaiter().GetResult()!).NextScanAttemptAtUtc is not null,
            "the promotion is deferred");
        Assert.Equal(FileRecordStatus.Scanning, waiting.Status);
        await File.WriteAllTextAsync(quarantinePath, "infected");
        await WaitForStatusAsync(file.Id, FileRecordStatus.Infected);
        Assert.Equal(["infected"], _clamd.Scans);
        Assert.False(File.Exists(_context.CleanPath(file.Id)));
    }

    // The worker waits for the test before it locks the row of the file.
    [Fact]
    public async Task DeletionWhileTheTestBeforeAPromotionHangs_DoesNotWait()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost(timeoutSeconds: 20);
        FileRecord file = await InsertScannedCleanAsync("clean", DateTimeOffset.UtcNow.AddHours(1));
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => selfTest.HasValidPass, "ClamAV passed");
        _clamd.Silent = true;
        selfTest.ReportConnectionLost();
        int connections = _clamd.Connections;
        await MakeDueAsync(file);
        await StorageMaintenanceTestContext.WaitUntilAsync(() => _clamd.Connections > connections, "the test began");

        using HttpClient client = _context.CreateClient(host);
        long started = Stopwatch.GetTimestamp();
        using HttpResponseMessage response = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{file.Id}", file.OwnerId);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.False(selfTest.HasValidPass);
        Assert.False(selfTest.IsMissed, "The test ended before the deletion.");
    }

    // Without the self-test, the last check before Clean would silently be left out.
    [Fact]
    public async Task MissingSelfTest_PreventsTheStart()
    {
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ClamAvSelfTest>();
                services.RemoveAll<IClamAvClient>();
                services.AddSingleton<IClamAvClient>(provider => provider.GetRequiredService<ClamAvClient>());
            }));

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => _ = host.Services);

        Assert.Contains(nameof(ClamAvSelfTest), exception.Message, StringComparison.Ordinal);
    }

    // For example after a restart of the API. Its first check of ClamAV has to pass.
    [Fact]
    public async Task ScannedFile_IsPromotedOnlyAfterAPassedTest_WithoutANewScan()
    {
        FileRecord file = await InsertScannedCleanAsync("clean", dueAtUtc: null);
        await using WebApplicationFactory<Program> host = CreateHost();
        var availability = host.Services.GetRequiredService<ClamAvAvailability>();
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => availability.LastCheck is { IsAvailable: false }, "the worker noticed the outage");
        FileRecord waiting = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal(FileRecordStatus.Scanning, waiting.Status);
        Assert.Equal(FileStorageState.Quarantine, waiting.StorageState);
        Assert.False(File.Exists(_context.CleanPath(file.Id)));

        _clamd.Start();
        await WaitForStatusAsync(file.Id, FileRecordStatus.Clean);

        Assert.Empty(_clamd.Scans);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(file.Id));
    }

    // The disk is full at every test, but not when the worker looks at it. Only the test knows that ClamAV had no space.
    [Fact]
    public async Task TestWithoutSpace_FilesWait_AndNothingLooksLikeAWrongClamAv()
    {
        FileRecord waiting = await _context.InsertWaitingAsync("clean");
        FileRecord scanned = await InsertScannedCleanAsync("scanned", dueAtUtc: null);
        var disk = new FakeDisk();
        _clamd.SelfTestAnswer = check => disk.FillDuring(() => FakeClamd.PassSelfTest(check));
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost(disk: disk);
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => _clamd.SelfTests >= 3, "the test was repeated");

        Assert.False(selfTest.HasValidPass);
        Assert.False(selfTest.HasFailed);
        Assert.True(host.Services.GetRequiredService<ClamAvAvailability>().LastCheck is { IsAvailable: true });
        Assert.Empty(_clamd.Scans);
        // Not even claimed.
        Assert.Empty(await _context.LoadAuditsAsync(waiting.Id));
        Assert.Equal(FileRecordStatus.PendingScan, (await _context.LoadRecordAsync(waiting.Id))!.Status);
        Assert.Equal(FileRecordStatus.Scanning, (await _context.LoadRecordAsync(scanned.Id))!.Status);
        Assert.False(File.Exists(_context.CleanPath(scanned.Id)));
        using (HttpClient client = host.CreateClient())
        {
            using HttpResponseMessage ready = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        await WaitForStatusAsync(waiting.Id, FileRecordStatus.Clean);
        await WaitForStatusAsync(scanned.Id, FileRecordStatus.Clean);
        Assert.Equal(["clean"], _clamd.Scans);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(waiting.Id));
    }

    // The scan before it is slow, so the file needs a new test after its claim.
    [Fact]
    public async Task TestWithoutSpaceAfterTheClaim_GivesTheFileBack_AndClamAvCountsAsAvailable()
    {
        FileRecord file = await _context.InsertWaitingAsync("clean");
        var disk = new FakeDisk();
        _clamd.Answer = _ =>
        {
            Thread.Sleep(ClamAvSelfTest.MaximumSilence + TimeSpan.FromMilliseconds(100));
            return "stream: OK";
        };
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost(disk: disk, isWorkerEnabled: false);
        // The promotion of a file would already renew the test, so the first scan is one without a file.
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<FileScanProcessor>();
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        ClamAvScanResult result = await host.Services.GetRequiredService<IClamAvClient>()
            .ScanAsync(new MemoryStream("before"u8.ToArray()), default);
        Assert.Equal(ScanAttemptResult.Clean, result.Result);
        host.Services.GetRequiredService<ClamAvAvailability>().ReportAnswered();
        _clamd.SelfTestAnswer = check => disk.FillDuring(() => FakeClamd.PassSelfTest(check));

        Assert.False(await processor.ProcessNextAsync(default));

        Assert.True(selfTest.LacksSpace);
        Assert.True(host.Services.GetRequiredService<ClamAvAvailability>().LastCheck is { IsAvailable: true });
        Assert.Equal(["before"], _clamd.Scans);
        Assert.Equal(
            [AuditEventType.ScanStarted, AuditEventType.ScanFailed],
            (await _context.LoadAuditsAsync(file.Id)).Select(audit => audit.EventType));
        FileRecord waiting = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal((FileRecordStatus.PendingScan, 0), (waiting.Status, waiting.ScanAttemptCount));
    }

    // ClamAV gives wrong answers and is repaired, both after the scan of the file. Then its promotion is due.
    private async Task FailOnceAndMakeDueAsync(WebApplicationFactory<Program> host, FileRecord file)
    {
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => selfTest.HasValidPass, "ClamAV passed");
        _clamd.SelfTestAnswer = _ => "stream: OK";
        selfTest.ReportConnectionLost();
        Assert.Null(await selfTest.GetPassAsync(default));
        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        await MakeDueAsync(file);
    }

    private async Task MakeDueAsync(FileRecord file)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.Attach(file);
        file.NextScanAttemptAtUtc = null;
        await dbContext.SaveChangesAsync();
    }

    private WebApplicationFactory<Program> CreateHost(
        int timeoutSeconds = 2,
        FakeDisk? disk = null,
        bool isWorkerEnabled = true) => factory.WithWebHostBuilder(builder =>
    {
        if (disk is not null)
        {
            builder.ConfigureTestServices(services => services.AddSingleton<ITemporarySpaceProbe>(disk));
        }

        builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClamAV:Port"] = _clamd.Port.ToString(),
            ["ClamAV:TimeoutSeconds"] = timeoutSeconds.ToString(),
            ["ScannerWorker:Enabled"] = isWorkerEnabled ? "true" : "false",
            ["ScannerWorker:InitialRetryDelaySeconds"] = "1",
            ["ScannerWorker:MaximumRetryDelaySeconds"] = "2",
            ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
        }));
    });

    // A file whose scan completed as clean and that only waits for its promotion.
    private async Task<FileRecord> InsertScannedCleanAsync(string content, DateTimeOffset? dueAtUtc)
    {
        // Inserted with its status, because the worker would claim a waiting file at once.
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(content);
        FileRecord record = StorageMaintenanceTestContext.NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Scanning,
            FileStorageState.Quarantine,
            bytes.Length);
        record.Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = record.CreatedAtUtc;
        record.ActiveScanAttemptId = Guid.NewGuid();
        record.NextScanAttemptAtUtc = dueAtUtc;
        await File.WriteAllBytesAsync(_context.QuarantinePath(record.Id), bytes);
        await _context.InsertAsync(record, new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = record.CreatedAtUtc,
            CompletedAtUtc = record.CreatedAtUtc,
            Result = ScanAttemptResult.Clean
        });
        return record;
    }

    private async Task WaitForStatusAsync(Guid fileId, FileRecordStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while ((await _context.LoadRecordAsync(fileId))!.Status != status)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class FakeDisk : ITemporarySpaceProbe
    {
        private volatile bool _isFull;
        private int _fullReads;

        // The measurement during a scan sees that the disk is full. Afterwards there is enough space again.
        public string FillDuring(Func<string> answer)
        {
            int reads = Volatile.Read(ref _fullReads);
            _isFull = true;
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _fullReads) > reads, TimeSpan.FromSeconds(30)));
            _isFull = false;
            return answer();
        }

        public TemporarySpace Read(string directoryPath)
        {
            if (!_isFull)
            {
                return new TemporarySpace(1L << 50, 1L << 40);
            }

            Interlocked.Increment(ref _fullReads);
            return new TemporarySpace(0, 1L << 40);
        }
    }
}
