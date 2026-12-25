using System.Diagnostics.Metrics;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Telemetry;

namespace FileSentry.Api.Application.Storage;

// The metrics of storage maintenance. All numbers come from the report of a run, which also makes its
// log line. docs/metrics.md defines the names and values.
public sealed class StorageMaintenanceMetrics
{
    private const string ModeAttribute = "filesentry.maintenance.mode";
    private const string OutcomeAttribute = "filesentry.maintenance.outcome";
    private const string FindingAttribute = "filesentry.maintenance.finding";

    private static readonly StorageFinding[] Findings =
        [.. Enum.GetValues<StorageFinding>().Where(finding => finding != StorageFinding.Consistent)];

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StorageMaintenanceMetrics> _logger;
    private readonly Counter<long> _runs;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _resolved;

    // A report does not change after its run, so the gauge reads it without a lock.
    private volatile StorageMaintenanceReport? _lastFinished;
    private long _lastCompleteUnixSeconds;

    public StorageMaintenanceMetrics(
        FileSentryMeter meter,
        TimeProvider timeProvider,
        ILogger<StorageMaintenanceMetrics> logger)
    {
        _timeProvider = timeProvider;
        _logger = logger;
        _runs = meter.Meter.CreateCounter<long>("filesentry.maintenance.runs", "{run}");
        _duration = meter.Meter.CreateHistogram(
            "filesentry.maintenance.duration",
            "s",
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [0.1, 0.5, 1, 5, 10, 30, 60, 300, 600, 1800, 3600, 7200, 14400]
            });
        _resolved = meter.Meter.CreateCounter<long>("filesentry.maintenance.resolved", "{finding}");
        // Gauges are read in this order and written in the opposite one, so an export during Record never
        // shows a new time with old findings.
        _ = meter.Meter.CreateObservableGauge("filesentry.maintenance.last_complete", ObserveLastComplete, "s");
        _ = meter.Meter.CreateObservableGauge("filesentry.maintenance.findings", ObserveFindings, "{finding}");
    }

    // Called once for each run, however it ended. It never throws, so it cannot change the result.
    internal void Record(StorageMaintenanceReport report)
    {
        try
        {
            // Only a run that reached its end has a log line.
            if (report.Outcome is StorageMaintenanceOutcome.Complete or StorageMaintenanceOutcome.Incomplete)
            {
                _lastFinished = report;
            }

            if (report.Outcome == StorageMaintenanceOutcome.Complete)
            {
                Volatile.Write(ref _lastCompleteUnixSeconds, _timeProvider.GetUtcNow().ToUnixTimeSeconds());
            }

            var outcome = new KeyValuePair<string, object?>(OutcomeAttribute, GetName(report.Outcome));
            _runs.Add(1, new KeyValuePair<string, object?>(ModeAttribute, GetName(report.Mode)), outcome);
            _duration.Record(report.Duration.TotalSeconds, outcome);

            // Also for a run that failed later, because these bytes or records are gone.
            foreach (StorageFinding finding in Findings)
            {
                long resolved = report.ResolvedInThisRun(finding);
                if (resolved > 0)
                {
                    _resolved.Add(resolved, new KeyValuePair<string, object?>(FindingAttribute, GetName(finding)));
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "The metrics of a storage maintenance run could not be recorded ({ExceptionType}).",
                exception.GetType().Name);
        }
    }

    // Only a complete check proves that there is nothing, so otherwise a zero is left out.
    private IEnumerable<Measurement<long>> ObserveFindings()
    {
        StorageMaintenanceReport? report = _lastFinished;
        return report is null
            ? []
            : Findings
                .Where(finding => report.Outcome == StorageMaintenanceOutcome.Complete
                    || report.Detected(finding) > 0)
                .Select(finding => new Measurement<long>(
                    report.Detected(finding),
                    new KeyValuePair<string, object?>(FindingAttribute, GetName(finding))));
    }

    private IEnumerable<Measurement<long>> ObserveLastComplete()
    {
        long seconds = Volatile.Read(ref _lastCompleteUnixSeconds);
        return seconds == 0 ? [] : [new Measurement<long>(seconds)];
    }

    // The names are a contract, so renaming an enum member must not change them.
    private static string GetName(StorageMaintenanceMode mode) => mode switch
    {
        StorageMaintenanceMode.ReportOnly => "report_only",
        StorageMaintenanceMode.Enforce => "enforce",
        _ => "other"
    };

    private static string GetName(StorageMaintenanceOutcome outcome) => outcome switch
    {
        StorageMaintenanceOutcome.Complete => "complete",
        StorageMaintenanceOutcome.Incomplete or StorageMaintenanceOutcome.Stopped => "incomplete",
        StorageMaintenanceOutcome.Skipped => "skipped",
        StorageMaintenanceOutcome.Failed => "failed",
        _ => "other"
    };

    private static string GetName(StorageFinding finding) => finding switch
    {
        StorageFinding.UnverifiableRoot => "unverifiable_root",
        StorageFinding.UnexpectedEntry => "unexpected_entry",
        StorageFinding.UnverifiableEntry => "unverifiable_entry",
        StorageFinding.FutureTimestamp => "future_timestamp",
        StorageFinding.RecentEntry => "recent_entry",
        StorageFinding.InFlightEntry => "in_flight_entry",
        StorageFinding.RecordBusy => "record_busy",
        StorageFinding.CircuitOpen => "circuit_open",
        StorageFinding.ExpiredTempFile => "expired_temp_file",
        StorageFinding.OrphanedFile => "orphaned_file",
        StorageFinding.DeletedRecordFile => "deleted_record_file",
        StorageFinding.MissingBytes => "missing_bytes",
        StorageFinding.SizeMismatch => "size_mismatch",
        StorageFinding.DuplicateCopy => "duplicate_copy",
        StorageFinding.MisplacedCopy => "misplaced_copy",
        StorageFinding.UnpromotedCopy => "unpromoted_copy",
        StorageFinding.ExpiredFailedScan => "expired_failed_scan",
        StorageFinding.ExpiredDeletedRecord => "expired_deleted_record",
        StorageFinding.ContentMismatch => "content_mismatch",
        StorageFinding.InterruptedPromotion => "interrupted_promotion",
        _ => "other"
    };
}
