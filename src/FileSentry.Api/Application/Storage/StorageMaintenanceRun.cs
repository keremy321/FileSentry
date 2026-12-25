using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;

namespace FileSentry.Api.Application.Storage;

// State of one maintenance run: fixed cutoffs, the report, trusted areas, the time limit, log caps,
// and the check it works on, which can continue in the next run.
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
    private readonly HashSet<StorageArea> _unverifiableAreas = [];
    private readonly StoragePathProvider _storagePaths;
    private readonly StorageIdentityGate _storageIdentity;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly long _startedTimestamp;
    private readonly TimeSpan _timeLimit;
    private int _loggedFailures;

    public StorageMaintenanceRun(
        StorageMaintenanceReport report,
        StorageMaintenanceCheck check,
        StorageMaintenanceOptions options,
        StoragePathProvider storagePaths,
        StorageIdentityGate storageIdentity,
        TimeProvider timeProvider,
        ILogger logger)
    {
        Report = report;
        Check = check;
        StartedAtUtc = timeProvider.GetUtcNow();
        _startedTimestamp = timeProvider.GetTimestamp();
        _timeLimit = options.RunTimeLimit;
        MinimumAge = TimeSpan.FromMinutes(options.MinimumAgeMinutes);
        MaximumActionsPerPass = options.MaximumActionsPerPass;
        ScanFailedRetentionDays = options.ScanFailedRetentionDays;
        DeletedRecordRetentionDays = options.DeletedRecordRetentionDays;
        _storagePaths = storagePaths;
        _storageIdentity = storageIdentity;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public StorageMaintenanceReport Report { get; }

    public StorageMaintenanceCheck Check { get; }

    public string CorrelationId => Report.CorrelationId;

    public bool Enforce => Report.Mode == StorageMaintenanceMode.Enforce;

    public DateTimeOffset StartedAtUtc { get; }

    public TimeSpan MinimumAge { get; }

    public int MaximumActionsPerPass { get; }

    public int ScanFailedRetentionDays { get; }

    public int DeletedRecordRetentionDays { get; }

    public TimeSpan Elapsed => _timeProvider.GetElapsedTime(_startedTimestamp);

    // Asked only after a step and never before the first one, so every run makes progress.
    public bool IsTimeUp => Elapsed >= _timeLimit;

    public bool AreAllAreasVerified => _unverifiableAreas.Count == 0;

    // A part of the check could not be made, and no later run of this check makes it up. A cleanup
    // that reached its limit is not such a case, because it only leaves expired items for a later one.
    public void MarkIncomplete() => Check.LeftUnchecked = true;

    public bool IsVerified(StorageArea area) => !_unverifiableAreas.Contains(area);

    public string GetRootPath(StorageArea area) => area switch
    {
        StorageArea.Temp => _storagePaths.TempRootPath,
        StorageArea.Quarantine => _storagePaths.QuarantineRootPath,
        StorageArea.Clean => _storagePaths.CleanRootPath,
        _ => throw new ArgumentOutOfRangeException(nameof(area))
    };

    // The one place that decides whether an area can be trusted now. Every run asks it for each area
    // before its first step, and again before each removal. An area that failed once stays excluded from this
    // run.
    public bool VerifyArea(StorageArea area)
    {
        if (!IsVerified(area))
        {
            return false;
        }

        try
        {
            StorageInspector.VerifyRoot(GetRootPath(area));
            // An area of another installation is not trusted, and neither is one that cannot be checked.
            return _storageIdentity.IsVerified()
                ? true
                : throw new IOException("The storage identity is not verified.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MarkAreaUnverifiable(area, exception);
            return false;
        }
    }

    // Directly before each change, after the records that allow it were read on the same connection: the
    // database can have been replaced since the start of the run. Then the change is left out, so the run is not
    // complete.
    public async Task<bool> IsStorageVerifiedAsync(
        FileSentryDbContext dbContext,
        CancellationToken cancellationToken)
    {
        bool isVerified = await _storageIdentity.IsVerifiedAsync(dbContext, cancellationToken);
        if (!isVerified)
        {
            MarkIncomplete();
        }

        return isVerified;
    }

    // Once an area fails verification or enumeration, every later pass of this run that
    // depends on it is skipped (fail closed).
    public void MarkAreaUnverifiable(StorageArea area, Exception exception)
    {
        _unverifiableAreas.Add(area);
        Count(StorageFinding.UnverifiableRoot);
        _logger.LogError(
            "Storage area {StorageArea} could not be verified ({ExceptionType}); dependent checks were skipped. CorrelationId={CorrelationId}",
            area,
            exception.GetType().Name,
            CorrelationId);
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
