using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Options;

public sealed class StorageMaintenanceOptionsValidator : IValidateOptions<StorageMaintenanceOptions>
{
    private const string Section = StorageMaintenanceOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, StorageMaintenanceOptions options)
    {
        var failures = new List<string>();

        if (!Enum.IsDefined(options.Mode))
        {
            failures.Add($"{Section}:Mode must be ReportOnly or Enforce.");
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
}
