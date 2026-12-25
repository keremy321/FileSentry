using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Options;

// configuration is the application configuration the options were bound from; it is null only
// when validating options constructed directly (tests).
public sealed class StorageMaintenanceOptionsValidator(IConfiguration? configuration = null)
    : IValidateOptions<StorageMaintenanceOptions>
{
    private const string Section = StorageMaintenanceOptions.SectionName;
    private const string ModeKey = Section + ":Mode";

    public ValidateOptionsResult Validate(string? name, StorageMaintenanceOptions options)
    {
        var failures = new List<string>();

        // The enum binder also accepts numeric values ("1") and comma-separated flag
        // combinations ("ReportOnly, Enforce") that resolve to Enforce, so the raw value must
        // name exactly one mode before the bound value is trusted.
        if (!Enum.IsDefined(options.Mode) || !IsValidModeValue(configuration?[ModeKey]))
        {
            failures.Add($"{ModeKey} must be ReportOnly or Enforce.");
        }

        AddRangeFailure(
            failures,
            nameof(options.StartupDelaySeconds),
            options.StartupDelaySeconds,
            StorageMaintenanceOptions.MinimumStartupDelaySeconds,
            StorageMaintenanceOptions.MaximumStartupDelaySeconds);
        AddRangeFailure(
            failures,
            nameof(options.IntervalMinutes),
            options.IntervalMinutes,
            StorageMaintenanceOptions.MinimumIntervalMinutes,
            StorageMaintenanceOptions.MaximumIntervalMinutes);
        AddRangeFailure(
            failures,
            nameof(options.MaximumRunMinutes),
            options.MaximumRunMinutes ?? StorageMaintenanceOptions.DefaultMaximumRunMinutes,
            StorageMaintenanceOptions.MinimumRunMinutes,
            StorageMaintenanceOptions.LargestMaximumRunMinutes);
        AddRangeFailure(
            failures,
            nameof(options.MinimumAgeMinutes),
            options.MinimumAgeMinutes,
            StorageMaintenanceOptions.MinimumMinimumAgeMinutes,
            StorageMaintenanceOptions.MaximumMinimumAgeMinutes);
        AddRangeFailure(
            failures,
            nameof(options.MaximumActionsPerPass),
            options.MaximumActionsPerPass,
            StorageMaintenanceOptions.MinimumActionsPerPass,
            StorageMaintenanceOptions.MaximumActionsPerPassLimit);
        AddRetentionFailure(
            failures,
            nameof(options.ScanFailedRetentionDays),
            options.ScanFailedRetentionDays);
        AddRetentionFailure(
            failures,
            nameof(options.DeletedRecordRetentionDays),
            options.DeletedRecordRetentionDays);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void AddRangeFailure(
        List<string> failures,
        string key,
        int value,
        int minimum,
        int maximum)
    {
        if (value < minimum || value > maximum)
        {
            failures.Add($"{Section}:{key} must be between {minimum} and {maximum}.");
        }
    }

    private static void AddRetentionFailure(List<string> failures, string key, int value)
    {
        if (value != 0
            && (value < StorageMaintenanceOptions.MinimumRetentionDays
                || value > StorageMaintenanceOptions.MaximumRetentionDays))
        {
            failures.Add(
                $"{Section}:{key} must be 0 (disabled) or between "
                + $"{StorageMaintenanceOptions.MinimumRetentionDays} and "
                + $"{StorageMaintenanceOptions.MaximumRetentionDays}.");
        }
    }

    // A missing value keeps the ReportOnly default; otherwise exactly one mode name is accepted
    // (case-insensitive, no surrounding whitespace, no numbers or combinations).
    public static bool IsValidModeValue(string? rawValue) =>
        rawValue is null
        || string.Equals(rawValue, nameof(StorageMaintenanceMode.ReportOnly), StringComparison.OrdinalIgnoreCase)
        || string.Equals(rawValue, nameof(StorageMaintenanceMode.Enforce), StringComparison.OrdinalIgnoreCase);
}
