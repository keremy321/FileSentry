using System.Diagnostics.Metrics;
using System.Globalization;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace FileSentry.UnitTests;

public sealed class ScanMetricsTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly TimerClock _clock = new();
    private readonly SwitchableClient _client = new();
    private readonly FileSentryMeter _meter;
    private readonly ClamAvAvailability _availability;
    private readonly WorkerHealth _health;
    private readonly ScanMetrics _metrics;

    public ScanMetricsTests()
    {
        _meter = new FileSentryMeter(_services.GetRequiredService<IMeterFactory>());
        _availability = new ClamAvAvailability(
            _client, _clock, new RepeatedWarningFilter(_clock), NullLogger<ClamAvAvailability>.Instance);
        _health = new WorkerHealth(
            Options.Create(new ClamAvOptions()), Options.Create(new StorageMaintenanceOptions()), _clock);
        _metrics = new ScanMetrics(_meter, _availability, _health, _clock, NullLogger<ScanMetrics>.Instance);
    }

    public void Dispose() => _services.Dispose();

    // The list in docs/metrics.md.
    [Fact]
    public void EachFailureCode_HasItsFixedName()
    {
        string[] names =
        [
            "timeout", "scanner_unavailable", "malformed_response", "scanner_error", "scanner_size_limit",
            "file_missing", "storage_error", "worker_interrupted", "unknown"
        ];
        ScanFailureCode?[] codes = [.. Enum.GetValues<ScanFailureCode>().Cast<ScanFailureCode?>(), null, (ScanFailureCode)99];

        List<string> values = Record(() =>
        {
            foreach (ScanFailureCode? code in codes)
            {
                _metrics.RecordResult(CreateRecord(FileRecordStatus.ScanFailed, code, retry: true));
            }
        });

        Assert.Equal(
            names.Append("other").Append("other").SelectMany(name =>
                new[] { $"scan.attempts failed {name} 1", "scan.retries 1" }),
            values);
    }

    [Fact]
    public void EachReasonOfADeferral_HasItsFixedName()
    {
        PromotionDeferral[] reasons = [.. Enum.GetValues<PromotionDeferral>(), (PromotionDeferral)99];

        List<string> values = Record(() => Array.ForEach(reasons, _metrics.RecordDeferral));

        Assert.Equal(
            new[] { "other", "low_space", "not_writable", "flush_failed", "unreadable", "locked", "storage_not_verified", "other" }
                .Select(name => $"promotion.deferrals {name} 1"),
            values);
    }

    [Theory]
    [InlineData(FileRecordStatus.Clean, "clean", "clean")]
    [InlineData(FileRecordStatus.Infected, "infected", "infected")]
    [InlineData(FileRecordStatus.ScanFailed, "failed timeout", "scan_failed")]
    public void FinalResult_CountsTheFileAndItsTime(FileRecordStatus status, string outcome, string fileStatus)
    {
        // An infected file whose bytes could not be deleted has a code too, but its scan did not fail.
        ScanFailureCode? code = status switch
        {
            FileRecordStatus.ScanFailed => ScanFailureCode.Timeout,
            FileRecordStatus.Infected => ScanFailureCode.StorageError,
            _ => null
        };
        FileRecord record = CreateRecord(status, code);
        _clock.Advance(TimeSpan.FromSeconds(7));

        List<string> values = Record(() =>
            _metrics.RecordResult(record, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)));

        List<string> expected = [$"scan.attempts {outcome} 1", "scan.step.duration finalize 2"];
        if (status == FileRecordStatus.Clean)
        {
            expected.Add("scan.step.duration copy 3");
        }

        Assert.Equal([.. expected, $"scan.files {fileStatus} 1", "scan.time_to_result 7"], values);
    }

    [Fact]
    public void ClockThatWasSetBack_CausesNoNegativeTime()
    {
        FileRecord record = CreateRecord(FileRecordStatus.Clean);
        _clock.SetClock(_clock.GetUtcNow().AddDays(-1));

        Assert.Contains("scan.time_to_result 0", Record(() => _metrics.RecordResult(record)));
    }

    [Fact]
    public async Task Availability_IsTheLastCheck_AndMissingBeforeItAndWhenItIsOld()
    {
        Assert.DoesNotContain(ReadGauges(), IsAvailability);

        await _availability.CheckAsync(default);
        Assert.Contains("scanner.available 1", ReadGauges());
        _clock.SetClock(_clock.GetUtcNow().AddDays(-1));
        _clock.Advance(ScanMetrics.MaximumCheckAge);
        Assert.Contains("scanner.available 1", ReadGauges());
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(ReadGauges(), IsAvailability);

        _client.Answers = false;
        await _availability.CheckAsync(default);
        Assert.Contains("scanner.available 0", ReadGauges());
        _availability.ReportAnswered();
        Assert.Contains("scanner.available 1", ReadGauges());
        _availability.ReportConnectionFailed();
        Assert.Contains("scanner.available 0", ReadGauges());

        static bool IsAvailability(string value) => value.StartsWith("scanner.", StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyWorkersThatStarted_HaveSeries()
    {
        Assert.Empty(ReadGauges());
        _health.Scanner.Beat();
        _clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(["worker.progress.age scanner 3", "worker.stalled scanner 0"], ReadGauges());

        _health.Maintenance.WaitFor(TimeSpan.FromHours(1));
        _clock.Advance(_health.Scanner.Limit);

        Assert.Equal(
            [
                "worker.progress.age maintenance 0", "worker.progress.age scanner 338",
                "worker.stalled maintenance 0", "worker.stalled scanner 1"
            ],
            ReadGauges());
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
        _metrics.RecordResult(CreateRecord(FileRecordStatus.Clean), TimeSpan.Zero, TimeSpan.Zero);

        provider.ForceFlush();

        Assert.Equal((0.001, 300), exporter.Bounds["filesentry.scan.step.duration"]);
        Assert.Equal((0.05, 604800), exporter.Bounds["filesentry.scan.time_to_result"]);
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

        _metrics.RecordClaim(_metrics.GetTimestamp());
        _metrics.RecordScan(_metrics.GetTimestamp());
        _metrics.RecordResult(CreateRecord(FileRecordStatus.Clean));
        _metrics.RecordDeferral(PromotionDeferral.LowSpace);

        Assert.Equal(4, calls);
    }

    private FileRecord CreateRecord(FileRecordStatus status, ScanFailureCode? code = null, bool retry = false) => new()
    {
        OriginalFileName = "leaked.pdf",
        StorageName = "leaked",
        Sha256 = "leaked",
        DetectedMediaType = "application/pdf",
        Status = status,
        LastScanFailureCode = code,
        NextScanAttemptAtUtc = retry ? _clock.GetUtcNow() : null,
        CreatedAtUtc = _clock.GetUtcNow()
    };

    private List<string> Record(Action action)
    {
        var values = new List<string>();
        using MeterListener listener = Listen(values.Add);
        action();
        return values;
    }

    private List<string> ReadGauges()
    {
        var values = new List<string>();
        using MeterListener listener = Listen(values.Add);
        listener.RecordObservableInstruments();
        return [.. values.Order(StringComparer.Ordinal)];
    }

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
                value.ToString(null, CultureInfo.InvariantCulture)]));
    }

    private sealed class SwitchableClient : IClamAvClient
    {
        public bool Answers { get; set; } = true;

        public Task<bool> PingAsync(CancellationToken cancellationToken) => Task.FromResult(Answers);

        public Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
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
}
