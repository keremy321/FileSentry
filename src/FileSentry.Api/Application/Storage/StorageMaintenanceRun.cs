using FileSentry.Api.Infrastructure.Options;

namespace FileSentry.Api.Application.Storage;

// State of one maintenance run: fixed cutoffs, the report, verified roots, and log caps.
// Log fields are controlled: enum names, GUIDs, counts, and the run correlation only.
internal sealed class StorageMaintenanceRun
{
    public const string ActionNone = "None";
    public const string ActionKept = "Kept";
    public const string ActionReportOnly = "ReportOnly";
    public const string ActionRemove = "Remove";
    public const string ActionDelete = "Delete";
    public const string ActionPurge = "Purge";

    private const int MaximumLogLinesPerFinding = 100;

    private readonly int[] _loggedLines = new int[Enum.GetValues<StorageFinding>().Length];
    private readonly ILogger _logger;
    private int _loggedFailures;
    private bool _leftUnchecked;

    public StorageMaintenanceRun(
        StorageMaintenanceReport report,
        StorageMaintenanceOptions options,
        DateTimeOffset startedAtUtc,
        ILogger logger)
    {
        Report = report;
        StartedAtUtc = startedAtUtc;
        MinimumAge = TimeSpan.FromMinutes(options.MinimumAgeMinutes);
        MaximumActionsPerPass = options.MaximumActionsPerPass;
        ScanFailedRetentionDays = options.ScanFailedRetentionDays;
        DeletedRecordRetentionDays = options.DeletedRecordRetentionDays;
        _logger = logger;
    }

    public StorageMaintenanceReport Report { get; }

    public string CorrelationId => Report.CorrelationId;

    public bool Enforce => Report.Mode == StorageMaintenanceMode.Enforce;

    public DateTimeOffset StartedAtUtc { get; }

    public TimeSpan MinimumAge { get; }

    public int MaximumActionsPerPass { get; }

    public int ScanFailedRetentionDays { get; }

    public int DeletedRecordRetentionDays { get; }

    public bool TempRootVerified { get; set; }

    public bool QuarantineRootVerified { get; set; }

    public bool CleanRootVerified { get; set; }

    // True if every area and every retained record went through the checking passes. A cleanup that
    // reached its limit does not change that, because it only leaves expired items for a later run.
    public bool IsComplete =>
        TempRootVerified && QuarantineRootVerified && CleanRootVerified && !_leftUnchecked;

    // For a check that could not be made.
    public void MarkIncomplete() => _leftUnchecked = true;

    // Once an area fails verification or enumeration, every later pass of this run that
    // depends on it is skipped (fail closed).
    public void MarkAreaUnverifiable(StorageArea area)
    {
        switch (area)
        {
            case StorageArea.Temp:
                TempRootVerified = false;
                break;
            case StorageArea.Quarantine:
                QuarantineRootVerified = false;
                break;
            case StorageArea.Clean:
                CleanRootVerified = false;
                break;
        }
    }

    // Caps per-item failure log lines (for example repeated deletion failures) per run; the
    // findings themselves are still counted and appear in the run summary.
    public bool ShouldLogFailure()
    {
        if (_loggedFailures >= MaximumLogLinesPerFinding)
        {
            return false;
        }

        _loggedFailures++;
        return true;
    }

    // Counts without logging (bulk counts such as circuit-open candidates).
    public void Count(StorageFinding finding, long count = 1) => Report.Detect(finding, count);

    public void Resolve(StorageFinding finding) => Report.Resolve(finding);

    // Counts one finding about storage bytes identified by their generated object identifier.
    public void DetectObject(
        StorageFinding finding,
        StorageArea area,
        Guid? storageObjectId,
        string action)
    {
        Report.Detect(finding);
        if (!ShouldLog(finding, out LogLevel level))
        {
            return;
        }

        if (storageObjectId is Guid objectId)
        {
            _logger.Log(
                level,
                "Storage maintenance finding {StorageFinding} in {StorageArea} for {StorageObjectId}; action {MaintenanceAction}. CorrelationId={CorrelationId}",
                finding,
                area,
                objectId,
                action,
                CorrelationId);
        }
        else
        {
            _logger.Log(
                level,
                "Storage maintenance finding {StorageFinding} in {StorageArea}; action {MaintenanceAction}. CorrelationId={CorrelationId}",
                finding,
                area,
                action,
                CorrelationId);
        }
    }

    // Counts one finding about a file record.
    public void DetectRecord(StorageFinding finding, Guid fileRecordId, string action)
    {
        Report.Detect(finding);
        if (!ShouldLog(finding, out LogLevel level))
        {
            return;
        }

        _logger.Log(
            level,
            "Storage maintenance finding {StorageFinding} in {StorageArea} for {FileRecordId}; action {MaintenanceAction}. CorrelationId={CorrelationId}",
            finding,
            StorageArea.Records,
            fileRecordId,
            action,
            CorrelationId);
    }

    private bool ShouldLog(StorageFinding finding, out LogLevel level)
    {
        level = GetLevel(finding);
        if (finding == StorageFinding.Consistent || !_logger.IsEnabled(level))
        {
            return false;
        }

        ref int logged = ref _loggedLines[(int)finding];
        if (logged >= MaximumLogLinesPerFinding)
        {
            return false;
        }

        logged++;
        return true;
    }

    private static LogLevel GetLevel(StorageFinding finding) => finding switch
    {
        StorageFinding.MissingBytes
            or StorageFinding.UnverifiableEntry
            or StorageFinding.SizeMismatch => LogLevel.Error,
        StorageFinding.RecentEntry => LogLevel.Debug,
        // Expected transient coordination outcomes rather than inconsistencies.
        StorageFinding.InFlightEntry or StorageFinding.RecordBusy => LogLevel.Information,
        _ => LogLevel.Warning
    };
}
