using System.Diagnostics.Metrics;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Telemetry;

namespace FileSentry.Api.Application.Scanning;

// The metrics of scans and of the background workers. docs/metrics.md defines the names and values. It
// exists only if metrics are exported. Recording never throws, so it cannot change a scan or its result.
public sealed class ScanMetrics
{
    // ClamAvAvailability.IdleCheckInterval is shorter, so only a long step or a stuck worker exceeds it.
    public static readonly TimeSpan MaximumCheckAge = TimeSpan.FromMinutes(2);

    private const string OutcomeAttribute = "filesentry.scan.outcome";
    private const string ErrorAttribute = "error.type";
    private const string StatusAttribute = "filesentry.file.status";
    private const string StepAttribute = "filesentry.scan.step";
    private const string ReasonAttribute = "filesentry.promotion.reason";
    private const string ShortageAttribute = "filesentry.scan.shortage";
    private const string WorkerAttribute = "filesentry.worker";

    private readonly ClamAvAvailability _availability;
    private readonly WorkerHealth _health;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ScanMetrics> _logger;
    private readonly Counter<long> _attempts;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _files;
    private readonly Histogram<double> _stepDuration;
    private readonly Histogram<double> _timeToResult;
    private readonly Counter<long> _deferrals;
    private readonly Counter<long> _spaceShortages;

    public ScanMetrics(
        FileSentryMeter meter,
        ClamAvAvailability availability,
        WorkerHealth health,
        TimeProvider timeProvider,
        ILogger<ScanMetrics> logger)
    {
        _availability = availability;
        _health = health;
        _timeProvider = timeProvider;
        _logger = logger;
        _attempts = meter.Meter.CreateCounter<long>("filesentry.scan.attempts", "{attempt}");
        _retries = meter.Meter.CreateCounter<long>("filesentry.scan.retries", "{retry}");
        _files = meter.Meter.CreateCounter<long>("filesentry.scan.files", "{file}");
        _stepDuration = meter.Meter.CreateHistogram(
            "filesentry.scan.step.duration",
            "s",
            advice: new InstrumentAdvice<double>
            {
                // A scan may take 5 minutes at most.
                HistogramBucketBoundaries =
                    [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300]
            });
        _timeToResult = meter.Meter.CreateHistogram(
            "filesentry.scan.time_to_result",
            "s",
            advice: new InstrumentAdvice<double>
            {
                // Files can wait for days while ClamAV or storage cannot be used.
                HistogramBucketBoundaries =
                    [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 900, 3600, 14400, 86400, 604800]
            });
        _deferrals = meter.Meter.CreateCounter<long>("filesentry.promotion.deferrals", "{deferral}");
        _spaceShortages = meter.Meter.CreateCounter<long>("filesentry.scan.space.shortages", "{shortage}");
        _ = meter.Meter.CreateObservableGauge("filesentry.scanner.available", ObserveAvailable, "{state}");
        _ = meter.Meter.CreateObservableGauge("filesentry.worker.stalled", ObserveStalled, "{state}");
        _ = meter.Meter.CreateObservableGauge("filesentry.worker.progress.age", ObserveProgressAge, "s");
    }

    public long GetTimestamp() => _timeProvider.GetTimestamp();

    public TimeSpan GetElapsedTime(long startedTimestamp) => _timeProvider.GetElapsedTime(startedTimestamp);

    public void RecordClaim(long startedTimestamp) =>
        Try(() => RecordStep("claim", GetElapsedTime(startedTimestamp)));

    public void RecordScan(long startedTimestamp) =>
        Try(() => RecordStep("scan", GetElapsedTime(startedTimestamp)));

    // Call it once for each ended attempt, and only after its result was committed. Without times for an
    // attempt that was given up because its worker was interrupted.
    public void RecordResult(FileRecord record, TimeSpan? finalizeDuration = null, TimeSpan? copyDuration = null) =>
        Try(() =>
        {
            bool failed = record.Status == FileRecordStatus.ScanFailed;
            var outcome = new KeyValuePair<string, object?>(OutcomeAttribute, GetOutcome(record.Status));
            if (failed)
            {
                _attempts.Add(1, outcome, new(ErrorAttribute, GetName(record.LastScanFailureCode)));
            }
            else
            {
                _attempts.Add(1, outcome);
            }

            if (finalizeDuration is TimeSpan finalize)
            {
                RecordStep("finalize", finalize);
            }

            if (copyDuration is TimeSpan copy && record.Status == FileRecordStatus.Clean)
            {
                RecordStep("copy", copy);
            }

            if (failed && record.NextScanAttemptAtUtc is not null)
            {
                _retries.Add(1);
                return;
            }

            _files.Add(1, new KeyValuePair<string, object?>(StatusAttribute, GetFileStatus(record.Status)));
            // The wall clock, because the file can be older than this process. It can be set back.
            double seconds = (_timeProvider.GetUtcNow() - record.CreatedAtUtc).TotalSeconds;
            _timeToResult.Record(Math.Max(0, seconds));
        });

    // Call it after the new time of the promotion was committed.
    public void RecordDeferral(PromotionDeferral reason) => Try(() =>
        _deferrals.Add(1, new KeyValuePair<string, object?>(ReasonAttribute, GetName(reason))));

    // ClamAV had too little space for its temporary files: before a scan, so that files wait, or during one.
    public void RecordSpaceShortage(bool duringScan) => Try(() => _spaceShortages.Add(
        1, new KeyValuePair<string, object?>(ShortageAttribute, duringScan ? "during_scan" : "waiting")));

    private void RecordStep(string step, TimeSpan duration) =>
        _stepDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>(StepAttribute, step));

    private void Try(Action record)
    {
        try
        {
            record();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "The metrics of a scan could not be recorded ({ExceptionType}).",
                exception.GetType().Name);
        }
    }

    private Measurement<int>[] ObserveAvailable() =>
        _availability.GetRecentResult(MaximumCheckAge) is bool isAvailable
            ? [new Measurement<int>(isAvailable ? 1 : 0)]
            : [];

    private IEnumerable<Measurement<int>> ObserveStalled() =>
        StartedWorkers().Select(worker => new Measurement<int>(worker.IsStalled ? 1 : 0, GetAttribute(worker)));

    private IEnumerable<Measurement<double>> ObserveProgressAge() =>
        StartedWorkers().Select(worker => new Measurement<double>(
            (worker.Age ?? TimeSpan.Zero).TotalSeconds, GetAttribute(worker)));

    private IEnumerable<WorkerHeartbeat> StartedWorkers() =>
        new[] { _health.Scanner, _health.Maintenance }.Where(worker => worker.Age is not null);

    private static KeyValuePair<string, object?> GetAttribute(WorkerHeartbeat worker) =>
        new(WorkerAttribute, worker.Name);

    // The names are a contract, so renaming an enum member must not change them.
    private static string GetOutcome(FileRecordStatus status) => status switch
    {
        FileRecordStatus.Clean => "clean",
        FileRecordStatus.Infected => "infected",
        FileRecordStatus.ScanFailed => "failed",
        _ => "other"
    };

    private static string GetFileStatus(FileRecordStatus status) => status switch
    {
        FileRecordStatus.Clean => "clean",
        FileRecordStatus.Infected => "infected",
        FileRecordStatus.ScanFailed => "scan_failed",
        _ => "other"
    };

    private static string GetName(ScanFailureCode? failureCode) => failureCode switch
    {
        ScanFailureCode.Timeout => "timeout",
        ScanFailureCode.ScannerUnavailable => "scanner_unavailable",
        ScanFailureCode.MalformedResponse => "malformed_response",
        ScanFailureCode.ScannerError => "scanner_error",
        ScanFailureCode.ScannerSizeLimit => "scanner_size_limit",
        ScanFailureCode.FileMissing => "file_missing",
        ScanFailureCode.StorageError => "storage_error",
        ScanFailureCode.WorkerInterrupted => "worker_interrupted",
        ScanFailureCode.Unknown => "unknown",
        _ => "other"
    };

    private static string GetName(PromotionDeferral reason) => reason switch
    {
        PromotionDeferral.LowSpace => "low_space",
        PromotionDeferral.NotWritable => "not_writable",
        PromotionDeferral.FlushFailed => "flush_failed",
        PromotionDeferral.Unreadable => "unreadable",
        PromotionDeferral.Locked => "locked",
        PromotionDeferral.StorageNotVerified => "storage_not_verified",
        _ => "other"
    };
}
