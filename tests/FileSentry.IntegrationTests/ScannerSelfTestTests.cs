using System.Net;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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

    // ClamAV was wrong at some time after the scan, so it can have been wrong about this file too.
    [Fact]
    public async Task FailedTestBetweenScanAndPromotion_TheFileIsScannedAgain()
    {
        _clamd.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => selfTest.HasValidPass, "ClamAV passed");
        // The scanner said OK, and the promotion waits until later.
        FileRecord file = await InsertScannedCleanAsync("infected", DateTimeOffset.UtcNow.AddHours(1));
        _clamd.SelfTestAnswer = _ => "stream: OK";
        selfTest.ReportConnectionLost();
        Assert.Null(await selfTest.GetPassAsync(default));
        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            dbContext.Attach(file);
            file.NextScanAttemptAtUtc = null;
            await dbContext.SaveChangesAsync();
        }

        await WaitForStatusAsync(file.Id, FileRecordStatus.Infected);

        Assert.Equal(["infected"], _clamd.Scans);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(file.Id));
        List<AuditEvent> audits = await _context.LoadAuditsAsync(file.Id);
        Assert.Equal(
            [AuditEventType.ScanFailed, AuditEventType.ScanStarted, AuditEventType.MalwareDetected],
            audits.Select(audit => audit.EventType));
        Assert.Equal(ScanFailureCode.ScannerUnavailable, audits[0].FailureCode);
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

    private WebApplicationFactory<Program> CreateHost() => factory.WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClamAV:Port"] = _clamd.Port.ToString(),
            ["ClamAV:TimeoutSeconds"] = "2",
            ["ScannerWorker:Enabled"] = "true",
            ["ScannerWorker:InitialRetryDelaySeconds"] = "1",
            ["ScannerWorker:MaximumRetryDelaySeconds"] = "2",
            ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
        })));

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
}
