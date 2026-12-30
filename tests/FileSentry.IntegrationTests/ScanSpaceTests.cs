using System.Diagnostics.Metrics;
using System.Globalization;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.Api.Persistence;
using FileSentry.UnitTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// What happens to files if ClamAV has too little space for its temporary files. The API measures a fake disk here.
// scripts/test-stack-failures.sh does the same with a real one.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScanSpaceTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int MaximumAttempts = 3;
    private static readonly TemporarySpace Plenty = new(1L << 40, 10_000_000);
    private static readonly TemporarySpace Full = new(0, 10_000_000);
    private static readonly TemporarySpace NoFiles = new(1L << 40, 0);

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly OtlpReceiver _receiver = new();
    private readonly FakeClamd _clamd = new();
    private readonly TimerClock _clock = new();
    private readonly FakeDisk _disk = new() { Space = Plenty };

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

    [Theory]
    [InlineData("bytes")]
    [InlineData("files")]
    [InlineData("unknown")]
    public async Task WithoutSpace_FilesWait_AndContinueByThemselves(string missing)
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using ShortageCounter shortages = CreateCounter(host);
        _disk.Space = missing switch
        {
            "bytes" => Full,
            "files" => NoFiles,
            _ => null
        };
        // Without a waiting file there is nothing to report.
        Assert.False(await ProcessNextAsync(host));
        Assert.Empty(shortages.Values);
        FileRecord clean = await _context.InsertWaitingAsync("clean");
        FileRecord infected = await _context.InsertWaitingAsync("infected");

        for (int look = 0; look < 2 * MaximumAttempts; look++)
        {
            Assert.False(await ProcessNextAsync(host));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        foreach (FileRecord file in new[] { clean, infected })
        {
            await AssertStateAsync(file, FileRecordStatus.PendingScan, attempts: 0);
            Assert.True(File.Exists(_context.QuarantinePath(file.Id)));
            Assert.Empty(await _context.LoadAuditsAsync(file.Id));
        }

        Assert.Empty(_clamd.Scans);
        Assert.Equal(Enumerable.Repeat("waiting", 2 * MaximumAttempts), shortages.Values);

        _disk.Space = Plenty;
        Assert.True(await ProcessNextAsync(host));
        Assert.True(await ProcessNextAsync(host));
        await AssertStateAsync(clean, FileRecordStatus.Clean, attempts: 1);
        await AssertStateAsync(infected, FileRecordStatus.Infected, attempts: 1);
    }

    // A file that comes back after a crash or a failed attempt takes the same way as a new one.
    [Fact]
    public async Task RetryAndRecoveryAfterARestart_AlsoNeedSpace()
    {
        FileRecord interrupted = await _context.InsertWaitingAsync("interrupted");
        await StartAttemptAsync(interrupted);
        using WebApplicationFactory<Program> host = CreateHost();
        _disk.Space = Full;

        for (int look = 0; look < 5; look++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            await PrepareAsync(host);
            Assert.False(await ProcessNextAsync(host));
        }

        Assert.Empty(_clamd.Scans);
        await AssertStateAsync(interrupted, FileRecordStatus.PendingScan, attempts: 1);

        _disk.Space = Plenty;
        Assert.True(await ProcessNextAsync(host));
        await AssertStateAsync(interrupted, FileRecordStatus.Clean, attempts: 2);
    }

    // It is the file itself that uses up the space, so it must not block the others.
    [Fact]
    public async Task FileThatUsesUpTheSpace_FailsInTheEnd_AndTheOthersAreScanned()
    {
        FileRecord large = await _context.InsertWaitingAsync("large");
        FileRecord small = await _context.InsertWaitingAsync("small");
        using WebApplicationFactory<Program> host = CreateHost();
        using ShortageCounter shortages = CreateCounter(host);
        _clamd.Answer = content =>
        {
            // ClamAV deletes its temporary files before it answers, so the space is back then.
            if (content == "large")
            {
                int reads = _disk.FullReads;
                _disk.Space = Full;
                Assert.True(SpinWait.SpinUntil(() => _disk.FullReads > reads, TimeSpan.FromSeconds(30)));
                _disk.Space = Plenty;
            }

            return "stream: OK";
        };

        for (int round = 0; round < 2 * MaximumAttempts; round++)
        {
            await PrepareAsync(host);
            while (await ProcessNextAsync(host))
            {
            }

            _clock.Advance(TimeSpan.FromMinutes(5));
        }

        FileRecord record = await AssertStateAsync(large, FileRecordStatus.ScanFailed, MaximumAttempts);
        Assert.Equal(FileStorageState.Quarantine, record.StorageState);
        Assert.False(File.Exists(_context.CleanPath(large.Id)));
        await AssertStateAsync(small, FileRecordStatus.Clean, attempts: 1);
        Assert.Equal(Enumerable.Repeat("during_scan", MaximumAttempts), shortages.Values);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        List<ScanAttempt> attempts = await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .ScanAttempts.Where(attempt => attempt.FileRecordId == large.Id).ToListAsync();
        Assert.All(attempts, attempt => Assert.Equal(
            (ScanAttemptResult.Failed, ScanFailureCode.ScannerError), (attempt.Result, attempt.FailureCode)));
        Assert.DoesNotContain(
            await _context.LoadAuditsAsync(large.Id),
            audit => audit.EventType == AuditEventType.ScanClean);
    }

    [Fact]
    public async Task InfectedFile_IsRecorded_AlsoWithoutSpace()
    {
        FileRecord file = await _context.InsertWaitingAsync("infected");
        using WebApplicationFactory<Program> host = CreateHost();
        _clamd.Answer = _ =>
        {
            _disk.Space = Full;
            return "stream: Test-Signature FOUND";
        };

        Assert.True(await ProcessNextAsync(host));

        await AssertStateAsync(file, FileRecordStatus.Infected, attempts: 1);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/missing/filesentry-test")]
    public void WrongDirectory_StopsTheStart(string directory)
    {
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ClamAV:TemporaryDirectory"] = directory })));

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => _ = host.Services);

        Assert.Contains("ClamAV:TemporaryDirectory", exception.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private WebApplicationFactory<Program> CreateHost() => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Telemetry:Endpoint", _receiver.Endpoint);
        builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClamAV:Port"] = _clamd.Port.ToString(CultureInfo.InvariantCulture),
            ["ClamAV:TimeoutSeconds"] = "5",
            ["ScannerWorker:MaximumAttempts"] = MaximumAttempts.ToString(CultureInfo.InvariantCulture)
        }));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ITemporarySpaceProbe>(_disk);
            services.AddScoped(provider =>
                ActivatorUtilities.CreateInstance<FileScanWorkflowService>(provider, _clock));
        });
    });

    private static ShortageCounter CreateCounter(WebApplicationFactory<Program> host) =>
        new(host.Services.GetRequiredService<FileSentryMeter>().Meter);

    private static async Task<bool> ProcessNextAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().ProcessNextAsync(default);
    }

    private static async Task PrepareAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().PrepareDurableWorkAsync(default);
    }

    // The state of a file whose worker stopped during the scan.
    private async Task StartAttemptAsync(FileRecord record)
    {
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
            StartedAtUtc = record.CreatedAtUtc
        });
        await dbContext.SaveChangesAsync();
    }

    private async Task<FileRecord> AssertStateAsync(FileRecord file, FileRecordStatus status, int attempts)
    {
        FileRecord record = (await _context.LoadRecordAsync(file.Id))!;
        Assert.Equal((status, attempts), (record.Status, record.ScanAttemptCount));
        return record;
    }

    private sealed class FakeDisk : ITemporarySpaceProbe
    {
        private readonly Lock _lock = new();
        private TemporarySpace? _space;
        private int _fullReads;

        // Null if it cannot be measured.
        public TemporarySpace? Space
        {
            set
            {
                lock (_lock)
                {
                    _space = value;
                }
            }
        }

        public int FullReads => Volatile.Read(ref _fullReads);

        public TemporarySpace Read(string directoryPath)
        {
            lock (_lock)
            {
                if (_space == Full)
                {
                    Interlocked.Increment(ref _fullReads);
                }

                return _space ?? throw new IOException();
            }
        }
    }

    private sealed class ShortageCounter : IDisposable
    {
        private readonly MeterListener _listener = new();

        public ShortageCounter(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter && instrument.Name == "filesentry.scan.space.shortages")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
                Values.AddRange(Enumerable.Repeat((string)tags[0].Value!, (int)value)));
            _listener.Start();
        }

        public List<string> Values { get; } = [];

        public void Dispose() => _listener.Dispose();
    }
}
