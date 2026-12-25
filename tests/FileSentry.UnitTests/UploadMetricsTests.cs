using System.Diagnostics.Metrics;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace FileSentry.UnitTests;

public sealed class UploadMetricsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"filesentry-metrics-{Guid.NewGuid():N}");
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly ManualTime _time = new();
    private readonly FakeProbe _probe = new();
    private readonly FileSentryMeter _meter;
    private readonly StorageCapacityGuard _guard;
    private readonly StorageSpaceSampler _sampler;
    private readonly UploadMetrics _metrics;

    public UploadMetricsTests()
    {
        var paths = new StoragePathProvider(
            Options.Create(new StorageOptions { RootPath = _root }), new TestEnvironment(_root));
        IOptions<StorageCapacityOptions> options =
            Options.Create(new StorageCapacityOptions { MinimumFreeBytes = 50 });
        _meter = new FileSentryMeter(_services.GetRequiredService<IMeterFactory>());
        _guard = new StorageCapacityGuard(
            paths, _probe, options, new RepeatedWarningFilter(_time), NullLogger<StorageCapacityGuard>.Instance);
        _sampler = new StorageSpaceSampler(paths, _probe, _time);
        _metrics = new UploadMetrics(_meter, _guard, _sampler, options, NullLogger<UploadMetrics>.Instance);
    }

    public void Dispose()
    {
        _sampler.Dispose();
        _services.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("INVALID_MULTIPART", "invalid_multipart")]
    [InlineData("FILE_REQUIRED", "file_required")]
    [InlineData("MULTIPLE_FILES", "multiple_files")]
    [InlineData("EMPTY_FILE", "empty_file")]
    [InlineData("FILE_TOO_LARGE", "file_too_large")]
    [InlineData("UNSUPPORTED_EXTENSION", "unsupported_extension")]
    [InlineData("INVALID_DOCX", "invalid_docx")]
    [InlineData("INVALID_FILE_SIGNATURE", "invalid_file_signature")]
    [InlineData("FILE_TYPE_MISMATCH", "file_type_mismatch")]
    [InlineData("UPLOAD_TIMEOUT", "upload_timeout")]
    [InlineData("UPLOAD_CONCURRENCY_LIMITED", "upload_concurrency_limited")]
    [InlineData("UPLOAD_RATE_LIMITED", "upload_rate_limited")]
    [InlineData("STORAGE_QUOTA_EXCEEDED", "storage_quota_exceeded")]
    [InlineData("STORAGE_CAPACITY_EXCEEDED", "storage_capacity_exceeded")]
    [InlineData("SCAN_BACKLOG_FULL", "scan_backlog_full")]
    [InlineData("STORAGE_NOT_VERIFIED", "storage_not_verified")]
    [InlineData("UPLOAD_FAILED", "upload_failed")]
    [InlineData("NOT_IN_THE_LIST", "other")]
    [InlineData("accepted", "other")]
    public void OnlyCodesInTheListBecomeAnOutcome(string code, string outcome) =>
        Assert.Equal(outcome, UploadOutcome.FromErrorCode(code));

    [Theory]
    [InlineData(false, "other")]
    [InlineData(true, "canceled")]
    public void UploadWithoutAnOutcome_CountsOnce(bool aborted, string outcome)
    {
        List<string> values = Record(new UploadMeasurement(_time), aborted);

        Assert.Equal(["upload.active 1", "upload.active -1", $"uploads {outcome} 1"], values);
    }

    [Theory]
    [InlineData("upload", false, "uploads upload_failed 1")]
    [InlineData("upload", true, "uploads canceled 1")]
    [InlineData("authentication", false, null)]
    [InlineData(null, false, null)]
    public async Task UnhandledError_CountsOnce_AndOnlyForUploads(string? policy, bool aborted, string? expected)
    {
        using ServiceProvider services = new ServiceCollection()
            .AddScoped(_ => new UploadMeasurement(_time))
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = new CancellationToken(aborted)
        };
        context.SetEndpoint(new Endpoint(
            requestDelegate: null,
            new EndpointMetadataCollection(policy is null ? [] : [new EnableRateLimitingAttribute(policy)]),
            displayName: null));
        var middleware = new UploadMetricsMiddleware(
            _ => throw new InvalidOperationException("Simulated failure."), _metrics);
        var values = new List<string>();
        using MeterListener listener = Listen(values.Add);

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));

        Assert.Equal(expected is null ? [] : ["upload.active 1", "upload.active -1", expected], values);
    }

    [Fact]
    public void FirstOutcomeCounts()
    {
        var upload = new UploadMeasurement(_time);
        upload.End(UploadOutcome.CommitUnknown);
        upload.End(UploadOutcome.FromErrorCode("UPLOAD_FAILED"));

        Assert.Equal(
            ["upload.active 1", "upload.active -1", "uploads commit_unknown 1"], Record(upload, aborted: true));
    }

    [Fact]
    public void AcceptedUpload_HasTheTimeOfEachStep_AndOfTheWhole()
    {
        var upload = new UploadMeasurement(_time);
        (UploadStep? Step, int Seconds)[] times =
        [
            (null, 1), (UploadStep.Receive, 2), (UploadStep.Validate, 4), (UploadStep.Store, 8),
            (UploadStep.Commit, 16), (UploadStep.Store, 32), (UploadStep.Commit, 64), (null, 128)
        ];
        foreach ((UploadStep? step, int seconds) in times)
        {
            upload.Enter(step);
            _time.Advance(TimeSpan.FromSeconds(seconds));
        }

        upload.Accept(1234);

        Assert.Equal(
            [
                "upload.active 1", "upload.active -1", "uploads accepted 1", "upload.duration 255",
                "upload.size 1234", "upload.step.duration receive 2", "upload.step.duration validate 4",
                "upload.step.duration store 40", "upload.step.duration commit 80"
            ],
            Record(upload, aborted: false));
    }

    // The default buckets are made for milliseconds.
    [Fact]
    public void BucketsFitTheValues()
    {
        var exporter = new BucketExporter();
        using MeterProvider provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(FileSentryMeter.Name)
            .AddReader(new BaseExportingMetricReader(exporter))
            .Build();
        var upload = new UploadMeasurement(_time);
        upload.Accept(1);
        _metrics.Record(upload, aborted: false);

        provider.ForceFlush();

        Assert.Equal((0.001, 3600), exporter.Bounds["filesentry.upload.duration"]);
        Assert.Equal((0.001, 3600), exporter.Bounds["filesentry.upload.step.duration"]);
        Assert.Equal((1024, FileIngestionService.MaximumFileSizeBytes), exporter.Bounds["filesentry.upload.size"]);
    }

    [Fact]
    public void AnErrorWhileRecordingIsNotThrown()
    {
        int calls = 0;
        using MeterListener listener = Listen(_ =>
        {
            calls++;
            throw new InvalidOperationException("Simulated metric failure.");
        });

        _metrics.Start();
        _metrics.Record(new UploadMeasurement(_time), aborted: false);

        Assert.Equal(2, calls);
    }

    // ------------------------------------------------------------------ storage space

    [Fact]
    public async Task UnreadableArea_HasAStateButNoFreeSpace_UntilItIsReadable()
    {
        Assert.DoesNotContain(ReadGauges(), value => value.Contains("free ") || value.Contains("readable"));
        await _sampler.StartAsync(default);
        _time.RunTimer();
        Assert.Equal(
            ["free clean 300", "free quarantine 200", "free temp 100", "readable clean 1", "readable quarantine 1", "readable temp 1"],
            ReadSpace());

        _probe.Free["quarantine"] = null;
        _probe.Free["clean"] = 0;
        _time.Advance(StorageSpaceSampler.Interval);
        _time.RunTimer();
        Assert.Equal(
            ["free clean 0", "free temp 100", "readable clean 1", "readable quarantine 0", "readable temp 1"],
            ReadSpace());

        _probe.Free["quarantine"] = 201;
        _time.RunTimer();
        Assert.Contains("free quarantine 201", ReadSpace());
        Assert.Contains("readable quarantine 1", ReadSpace());
    }

    // For example a network disk that does not answer.
    [Fact]
    public async Task MeasurementThatDoesNotEnd_MakesTheSpaceUnreadable_AndBlocksNobody()
    {
        await _sampler.StartAsync(default);
        _time.RunTimer();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _probe.OnRead = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Task measurement = Task.Run(_time.RunTimer);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            _time.Advance(StorageSpaceSampler.MaximumAge);
            Assert.Contains("free temp 100", ReadSpace());

            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(["readable clean 0", "readable quarantine 0", "readable temp 0"], ReadSpace());
            await _sampler.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
        }

        await measurement;
    }

    [Fact]
    public async Task ReadingMetrics_NeverWaitsForTheLockOfTheGuard()
    {
        _probe.Free["temp"] = _probe.Free["quarantine"] = _probe.Free["clean"] = long.MaxValue;
        using StorageCapacityGuard.Reservation? upload = _guard.TryReserveUpload();
        using StorageCapacityGuard.Reservation? promotion = _guard.TryReservePromotion(7);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _probe.OnRead = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        // Holds the lock while it reads the disk.
        Task<StorageCapacityGuard.Reservation?> blocked = Task.Run(_guard.TryReserveUpload);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            List<string> gauges = await Task.Run(ReadGauges).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(
                [
                    "storage.free.minimum 50", "storage.reserved clean 7",
                    $"storage.reserved quarantine {FileIngestionService.MaximumFileSizeBytes}",
                    $"storage.reserved temp {FileIngestionService.MaximumFileSizeBytes}"
                ],
                gauges);
        }
        finally
        {
            release.Set();
        }

        (await blocked)?.Dispose();
    }

    private List<string> Record(UploadMeasurement upload, bool aborted)
    {
        var values = new List<string>();
        using MeterListener listener = Listen(values.Add);
        _metrics.Start();
        _metrics.Record(upload, aborted);
        return values;
    }

    private List<string> ReadGauges()
    {
        var values = new List<string>();
        using MeterListener listener = Listen(values.Add);
        listener.RecordObservableInstruments();
        return [.. values.Order(StringComparer.Ordinal)];
    }

    private List<string> ReadSpace() =>
        [.. ReadGauges()
            .Select(value => value["storage.".Length..])
            .Where(value => value.StartsWith("free ", StringComparison.Ordinal)
                || value.StartsWith("readable ", StringComparison.Ordinal))];

    private MeterListener Listen(Action<string> onValue)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter == _meter.Meter)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        return listener;

        void Add(Instrument instrument, IFormattable value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            onValue(string.Join(' ', [
                instrument.Name["filesentry.".Length..],
                .. tags.ToArray().Select(tag => (string)tag.Value!),
                value.ToString(null, System.Globalization.CultureInfo.InvariantCulture)]));
    }

    private sealed class BucketExporter : BaseExporter<Metric>
    {
        public Dictionary<string, (double Smallest, double Largest)> Bounds { get; } = [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (Metric metric in batch)
            {
                foreach (ref readonly MetricPoint point in metric.GetMetricPoints())
                {
                    if (metric.MetricType == MetricType.Histogram)
                    {
                        var bounds = new List<double>();
                        foreach (HistogramBucket bucket in point.GetHistogramBuckets())
                        {
                            bounds.Add(bucket.ExplicitBound);
                        }

                        Bounds[metric.Name] = (bounds[0], bounds[^2]);
                    }
                }
            }

            return ExportResult.Success;
        }
    }

    // An area without a value cannot be read.
    private sealed class FakeProbe : IStorageSpaceProbe
    {
        public Dictionary<string, long?> Free { get; } =
            new() { ["temp"] = 100, ["quarantine"] = 200, ["clean"] = 300 };

        public Action? OnRead { get; set; }

        public StorageSpace Read(string directoryPath)
        {
            OnRead?.Invoke();
            return new StorageSpace(
                directoryPath, Free[Path.GetFileName(directoryPath)] ?? throw new IOException("Simulated failure."));
        }
    }

    // Time stands still, and the timer runs only when a test says so.
    private sealed class ManualTime : TimeProvider
    {
        private long _timestamp = 1;
        private TimerCallback? _callback;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public void Advance(TimeSpan time) => Interlocked.Add(ref _timestamp, time.Ticks);

        public void RunTimer() => _callback!(null);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TestEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
