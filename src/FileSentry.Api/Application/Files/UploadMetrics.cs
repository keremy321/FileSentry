using System.Diagnostics.Metrics;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Files;

// The metrics of uploads and storage space. docs/metrics.md defines the names and values. Reading a
// gauge takes no lock and reads no disk.
public sealed class UploadMetrics
{
    private const string OutcomeAttribute = "filesentry.upload.outcome";
    private const string StepAttribute = "filesentry.upload.step";
    private const string AreaAttribute = "filesentry.storage.area";

    private static readonly (UploadStep Step, KeyValuePair<string, object?> Attribute)[] Steps =
    [
        (UploadStep.Receive, new(StepAttribute, "receive")),
        (UploadStep.Validate, new(StepAttribute, "validate")),
        (UploadStep.Store, new(StepAttribute, "store")),
        (UploadStep.Commit, new(StepAttribute, "commit"))
    ];

    private static readonly (StorageArea Area, KeyValuePair<string, object?> Attribute)[] Areas =
    [
        (StorageArea.Temp, new(AreaAttribute, "temp")),
        (StorageArea.Quarantine, new(AreaAttribute, "quarantine")),
        (StorageArea.Clean, new(AreaAttribute, "clean"))
    ];

    private readonly StorageCapacityGuard _guard;
    private readonly StorageSpaceSampler _space;
    private readonly ILogger<UploadMetrics> _logger;
    private readonly Counter<long> _uploads;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _stepDuration;
    private readonly Histogram<long> _size;
    private readonly UpDownCounter<long> _active;

    public UploadMetrics(
        FileSentryMeter meter,
        StorageCapacityGuard guard,
        StorageSpaceSampler space,
        IOptions<StorageCapacityOptions> options,
        ILogger<UploadMetrics> logger)
    {
        _guard = guard;
        _space = space;
        _logger = logger;
        // A body may take 5 minutes by default, and one hour at most.
        var durations = new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries =
                [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 3600]
        };
        _uploads = meter.Meter.CreateCounter<long>("filesentry.uploads", "{upload}");
        _duration = meter.Meter.CreateHistogram("filesentry.upload.duration", "s", advice: durations);
        _stepDuration = meter.Meter.CreateHistogram("filesentry.upload.step.duration", "s", advice: durations);
        _size = meter.Meter.CreateHistogram(
            "filesentry.upload.size",
            "By",
            advice: new InstrumentAdvice<long>
            {
                HistogramBucketBoundaries =
                    [1024, 10_240, 51_200, 102_400, 256_000, 512_000, 1_048_576, 2_097_152, 5_242_880, 10_485_760]
            });
        _active = meter.Meter.CreateUpDownCounter<long>("filesentry.upload.active", "{upload}");
        _ = meter.Meter.CreateObservableGauge("filesentry.storage.free", ObserveFree, "By");
        _ = meter.Meter.CreateObservableGauge("filesentry.storage.reserved", ObserveReserved, "By");
        long minimumFreeBytes = options.Value.MinimumFreeBytes;
        _ = meter.Meter.CreateObservableGauge("filesentry.storage.free.minimum", () => minimumFreeBytes, "By");
        _ = meter.Meter.CreateObservableGauge("filesentry.storage.readable", ObserveReadable, "{state}");
    }

    // Called once for each upload request, and Record once when it ended. Both never throw, so they
    // cannot change the result of an upload.
    public void Start() => Try(() => _active.Add(1));

    public void Record(UploadMeasurement upload, bool aborted) => Try(() =>
    {
        _active.Add(-1);
        // Without a response of our code, the request was aborted, or something unexpected rejected it.
        string outcome = upload.Outcome ?? (aborted ? UploadOutcome.Canceled : UploadOutcome.Other);
        _uploads.Add(1, new KeyValuePair<string, object?>(OutcomeAttribute, outcome));
        if (outcome != UploadOutcome.Accepted)
        {
            return;
        }

        _duration.Record(upload.Elapsed.TotalSeconds);
        _size.Record(upload.AcceptedBytes);
        foreach ((UploadStep step, KeyValuePair<string, object?> attribute) in Steps)
        {
            _stepDuration.Record(upload.GetDuration(step).TotalSeconds, attribute);
        }
    });

    private void Try(Action record)
    {
        try
        {
            record();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "The metrics of an upload could not be recorded ({ExceptionType}).",
                exception.GetType().Name);
        }
    }

    private IEnumerable<Measurement<long>> ObserveFree()
    {
        foreach ((StorageArea area, KeyValuePair<string, object?> attribute) in Areas)
        {
            if (_space.GetFreeBytes(area) is long freeBytes)
            {
                yield return new Measurement<long>(freeBytes, attribute);
            }
        }
    }

    private IEnumerable<Measurement<int>> ObserveReadable()
    {
        foreach ((StorageArea area, KeyValuePair<string, object?> attribute) in Areas)
        {
            if (_space.IsReadable(area) is bool readable)
            {
                yield return new Measurement<int>(readable ? 1 : 0, attribute);
            }
        }
    }

    private IEnumerable<Measurement<long>> ObserveReserved()
    {
        foreach ((StorageArea area, KeyValuePair<string, object?> attribute) in Areas)
        {
            yield return new Measurement<long>(_guard.ReadReservedBytes(area), attribute);
        }
    }
}
