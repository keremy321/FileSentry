using System.Diagnostics.Metrics;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace FileSentry.UnitTests;

public sealed class StorageMaintenanceMetricsTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    // The list in docs/metrics.md.
    private static readonly string[] FindingNames =
    [
        "unverifiable_root", "unexpected_entry", "unverifiable_entry", "future_timestamp", "recent_entry",
        "in_flight_entry", "record_busy", "circuit_open", "expired_temp_file", "orphaned_file",
        "deleted_record_file", "missing_bytes", "size_mismatch", "duplicate_copy", "misplaced_copy",
        "unpromoted_copy", "expired_failed_scan", "expired_deleted_record", "content_mismatch",
        "interrupted_promotion"
    ];

    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly SettableTimeProvider _clock = new();
    private readonly FileSentryMeter _meter;
    private readonly StorageMaintenanceMetrics _metrics;

    public StorageMaintenanceMetricsTests()
    {
        _meter = new FileSentryMeter(_services.GetRequiredService<IMeterFactory>());
        _metrics = new StorageMaintenanceMetrics(
            _meter, _clock, NullLogger<StorageMaintenanceMetrics>.Instance);
    }

    [Fact]
    public void EachFindingHasItsOwnNameAndNumber()
    {
        StorageFinding[] findings = [.. Enum.GetValues<StorageFinding>().Skip(1)];
        StorageMaintenanceReport report = CreateReport(StorageMaintenanceOutcome.Complete);
        foreach (StorageFinding finding in findings)
        {
            report.Detect(finding, 100 + (int)finding);
        }

        _metrics.Record(report);

        Assert.Equal(FindingNames.Length, findings.Length);
        Assert.Equal(
            FindingNames.Select((name, index) => $"findings {name} {101 + index}"),
            Read("filesentry.maintenance.findings"));
    }

    [Theory]
    [InlineData(StorageMaintenanceOutcome.Complete, "complete")]
    [InlineData(StorageMaintenanceOutcome.Incomplete, "incomplete")]
    [InlineData(StorageMaintenanceOutcome.Stopped, "incomplete")]
    [InlineData(StorageMaintenanceOutcome.Skipped, "skipped")]
    [InlineData(StorageMaintenanceOutcome.Failed, "failed")]
    public void OnlyACompleteRunReportsZerosAndItsTime(StorageMaintenanceOutcome outcome, string name)
    {
        var recorded = new List<string>();
        using MeterListener listener = Listen(recorded);
        Assert.Empty(Read("filesentry.maintenance.findings"));
        Assert.Empty(Read("filesentry.maintenance.last_complete"));

        _metrics.Record(CreateReport(outcome));

        Assert.Equal([$"runs enforce {name} 1", $"duration {name} 90"], recorded);
        bool complete = outcome == StorageMaintenanceOutcome.Complete;
        Assert.Equal(
            complete ? FindingNames.Select(finding => $"findings {finding} 0") : [],
            Read("filesentry.maintenance.findings"));
        Assert.Equal(
            complete ? [$"last_complete {Now.ToUnixTimeSeconds()}"] : [],
            Read("filesentry.maintenance.last_complete"));
    }

    [Theory]
    [InlineData(StorageMaintenanceOutcome.Stopped)]
    [InlineData(StorageMaintenanceOutcome.Skipped)]
    [InlineData(StorageMaintenanceOutcome.Failed)]
    public void ARunThatDidNotReachItsEndKeepsTheFindingsOfTheLastOne(StorageMaintenanceOutcome outcome)
    {
        StorageMaintenanceReport finished = CreateReport(StorageMaintenanceOutcome.Incomplete);
        finished.Detect(StorageFinding.OrphanedFile, 3);
        _metrics.Record(finished);
        StorageMaintenanceReport other = CreateReport(outcome);
        other.Detect(StorageFinding.MissingBytes);

        _metrics.Record(other);

        Assert.Equal(["findings orphaned_file 3"], Read("filesentry.maintenance.findings"));
    }

    [Fact]
    public void AnExportDuringRecordingNeverHasANewTimeWithOldFindings()
    {
        _metrics.Record(CreateReport(StorageMaintenanceOutcome.Complete));
        var gauges = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter == _meter.Meter && instrument.IsObservable)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            gauges.Add($"{ShortName(instrument.Name)} {value}");
            if (gauges.Count == 1)
            {
                // Another run ends between the first and the second gauge.
                _clock.Now += TimeSpan.FromHours(1);
                StorageMaintenanceReport next = CreateReport(StorageMaintenanceOutcome.Complete);
                next.Detect(StorageFinding.UnverifiableRoot, 7);
                _metrics.Record(next);
            }
        });
        listener.Start();

        listener.RecordObservableInstruments();

        Assert.Equal([$"last_complete {Now.ToUnixTimeSeconds()}", "findings 7"], gauges.Take(2));
    }

    // The SDK must not repeat a value that the gauge no longer has.
    [Fact]
    public void ValuesOfACompleteRunDisappearFromTheExport()
    {
        var exporter = new RecordingExporter();
        using MeterProvider provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(FileSentryMeter.Name)
            .AddReader(new BaseExportingMetricReader(exporter))
            .Build();
        _metrics.Record(CreateReport(StorageMaintenanceOutcome.Complete));
        provider.ForceFlush();
        Assert.Equal(FindingNames.Length, exporter.Findings.Count);
        // The default buckets are made for milliseconds.
        Assert.Equal(14400, exporter.LargestBucket);

        StorageMaintenanceReport incomplete = CreateReport(StorageMaintenanceOutcome.Incomplete);
        incomplete.Detect(StorageFinding.UnverifiableRoot);
        _metrics.Record(incomplete);
        provider.ForceFlush();

        Assert.Equal("unverifiable_root 1", Assert.Single(exporter.Findings));
    }

    [Fact]
    public void AnErrorWhileRecordingIsNotThrown()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter == _meter.Meter)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        int calls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("Simulated metric failure.");
        });
        listener.Start();

        _metrics.Record(CreateReport(StorageMaintenanceOutcome.Complete));

        Assert.Equal(1, calls);
    }

    public void Dispose() => _services.Dispose();

    private static StorageMaintenanceReport CreateReport(StorageMaintenanceOutcome outcome) => new()
    {
        CorrelationId = Guid.NewGuid().ToString("N"),
        Mode = StorageMaintenanceMode.Enforce,
        Outcome = outcome,
        Duration = TimeSpan.FromSeconds(90)
    };

    private List<string> Read(string instrument)
    {
        var values = new List<string>();
        using MeterListener listener = Listen(values);
        listener.RecordObservableInstruments();
        return [.. values.Where(value => value.StartsWith(ShortName(instrument) + " ", StringComparison.Ordinal))];
    }

    private MeterListener Listen(List<string> values)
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
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        return listener;

        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            values.Add(string.Join(' ', [
                ShortName(instrument.Name),
                .. tags.ToArray().Select(tag => (string)tag.Value!),
                value.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
    }

    private static string ShortName(string instrument) => instrument["filesentry.maintenance.".Length..];

    private sealed class RecordingExporter : BaseExporter<Metric>
    {
        public List<string> Findings { get; } = [];

        public double LargestBucket { get; private set; }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            Findings.Clear();
            foreach (Metric metric in batch)
            {
                foreach (ref readonly MetricPoint point in metric.GetMetricPoints())
                {
                    if (metric.Name == "filesentry.maintenance.findings")
                    {
                        foreach (KeyValuePair<string, object?> tag in point.Tags)
                        {
                            Findings.Add($"{tag.Value} {point.GetGaugeLastValueLong()}");
                        }
                    }
                    else if (metric.Name == "filesentry.maintenance.duration")
                    {
                        foreach (HistogramBucket bucket in point.GetHistogramBuckets())
                        {
                            LargestBucket = double.IsPositiveInfinity(bucket.ExplicitBound)
                                ? LargestBucket
                                : bucket.ExplicitBound;
                        }
                    }
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class SettableTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = StorageMaintenanceMetricsTests.Now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
