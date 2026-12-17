namespace FileSentry.Api.Infrastructure.Options;

public enum StorageMaintenanceMode
{
    // Detects and reports findings without changing files, records, or audit events.
    ReportOnly = 0,

    // Removes unreferenced bytes and applies the enabled retention policies.
    Enforce = 1
}

public sealed class StorageMaintenanceOptions
{
    public const string SectionName = "StorageMaintenance";

    public const int MinimumStartupDelaySeconds = 0;
    public const int MaximumStartupDelaySeconds = 86400;
    public const int MinimumIntervalMinutes = 5;
    public const int MaximumIntervalMinutes = 10080;
    public const int MinimumMinimumAgeMinutes = 15;
    public const int MaximumMinimumAgeMinutes = 10080;
    public const int MinimumActionsPerPass = 1;
    public const int MaximumActionsPerPassLimit = 10000;
    public const int MinimumRetentionDays = 1;
    public const int MaximumRetentionDays = 3650;

    public bool Enabled { get; set; } = true;

    public StorageMaintenanceMode Mode { get; set; } = StorageMaintenanceMode.ReportOnly;

    public int StartupDelaySeconds { get; set; } = 300;

    public int IntervalMinutes { get; set; } = 60;

    // Minimum age of an unreferenced or temporary file before maintenance may act on it.
    public int MinimumAgeMinutes { get; set; } = 60;

    // Circuit breaker for orphan passes and throttle for retention passes.
    public int MaximumActionsPerPass { get; set; } = 100;

    // 0 disables retention of terminal failed scans.
    public int ScanFailedRetentionDays { get; set; }

    // 0 disables purging of deleted records.
    public int DeletedRecordRetentionDays { get; set; }
}
