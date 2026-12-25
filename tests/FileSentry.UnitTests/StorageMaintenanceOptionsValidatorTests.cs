using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class StorageMaintenanceOptionsValidatorTests
{
    [Fact]
    public void Defaults_AreValidAndConservative()
    {
        var options = new StorageMaintenanceOptions();

        Assert.True(Validate(options).Succeeded);
        Assert.True(options.Enabled);
        Assert.Equal(StorageMaintenanceMode.ReportOnly, options.Mode);
        Assert.Equal(300, options.StartupDelaySeconds);
        Assert.Equal(60, options.IntervalMinutes);
        Assert.Equal(TimeSpan.FromMinutes(30), options.RunTimeLimit);
        Assert.Equal(60, options.MinimumAgeMinutes);
        Assert.Equal(100, options.MaximumActionsPerPass);
        Assert.Equal(0, options.ScanFailedRetentionDays);
        Assert.Equal(0, options.DeletedRecordRetentionDays);
    }

    [Theory]
    [InlineData(nameof(StorageMaintenanceOptions.StartupDelaySeconds), -1, false)]
    [InlineData(nameof(StorageMaintenanceOptions.StartupDelaySeconds), 0, true)]
    [InlineData(nameof(StorageMaintenanceOptions.StartupDelaySeconds), 86400, true)]
    [InlineData(nameof(StorageMaintenanceOptions.StartupDelaySeconds), 86401, false)]
    [InlineData(nameof(StorageMaintenanceOptions.IntervalMinutes), 4, false)]
    [InlineData(nameof(StorageMaintenanceOptions.IntervalMinutes), 5, true)]
    [InlineData(nameof(StorageMaintenanceOptions.IntervalMinutes), 10080, true)]
    [InlineData(nameof(StorageMaintenanceOptions.IntervalMinutes), 10081, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumRunMinutes), 0, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumRunMinutes), 1, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumRunMinutes), 1440, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumRunMinutes), 1441, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MinimumAgeMinutes), 14, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MinimumAgeMinutes), 15, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MinimumAgeMinutes), 10080, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MinimumAgeMinutes), 10081, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumActionsPerPass), 0, false)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumActionsPerPass), 1, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumActionsPerPass), 10000, true)]
    [InlineData(nameof(StorageMaintenanceOptions.MaximumActionsPerPass), 10001, false)]
    [InlineData(nameof(StorageMaintenanceOptions.ScanFailedRetentionDays), -1, false)]
    [InlineData(nameof(StorageMaintenanceOptions.ScanFailedRetentionDays), 0, true)]
    [InlineData(nameof(StorageMaintenanceOptions.ScanFailedRetentionDays), 1, true)]
    [InlineData(nameof(StorageMaintenanceOptions.ScanFailedRetentionDays), 3650, true)]
    [InlineData(nameof(StorageMaintenanceOptions.ScanFailedRetentionDays), 3651, false)]
    [InlineData(nameof(StorageMaintenanceOptions.DeletedRecordRetentionDays), -1, false)]
    [InlineData(nameof(StorageMaintenanceOptions.DeletedRecordRetentionDays), 0, true)]
    [InlineData(nameof(StorageMaintenanceOptions.DeletedRecordRetentionDays), 1, true)]
    [InlineData(nameof(StorageMaintenanceOptions.DeletedRecordRetentionDays), 3650, true)]
    [InlineData(nameof(StorageMaintenanceOptions.DeletedRecordRetentionDays), 3651, false)]
    public void NumericBoundaries_AreEnforced(string key, int value, bool expectedValid)
    {
        var options = new StorageMaintenanceOptions();
        typeof(StorageMaintenanceOptions).GetProperty(key)!.SetValue(options, value);

        ValidateOptionsResult result = Validate(options);

        Assert.Equal(expectedValid, result.Succeeded);
        if (!expectedValid)
        {
            Assert.Contains($"StorageMaintenance:{key} must be", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    public void UndefinedMode_FailsValidation(int mode)
    {
        ValidateOptionsResult result = Validate(new StorageMaintenanceOptions
        {
            Mode = (StorageMaintenanceMode)mode
        });

        Assert.True(result.Failed);
        Assert.Contains("StorageMaintenance:Mode must be", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Binding_EnvironmentStyleValues_ProducesValidOptions()
    {
        StorageMaintenanceOptions options = Bind(new Dictionary<string, string?>
        {
            ["StorageMaintenance:Enabled"] = "false",
            ["StorageMaintenance:Mode"] = "Enforce",
            ["StorageMaintenance:MinimumAgeMinutes"] = "15",
            ["StorageMaintenance:ScanFailedRetentionDays"] = "30"
        });

        Assert.True(Validate(options).Succeeded);
        Assert.False(options.Enabled);
        Assert.Equal(StorageMaintenanceMode.Enforce, options.Mode);
        Assert.Equal(15, options.MinimumAgeMinutes);
        Assert.Equal(30, options.ScanFailedRetentionDays);
    }

    // Compose passes an unset variable on as an empty value.
    [Theory]
    [InlineData("", 30)]
    [InlineData("90", 90)]
    public void Binding_EmptyRunLimit_UsesTheDefault(string value, int minutes)
    {
        StorageMaintenanceOptions options = Bind(new Dictionary<string, string?>
        {
            ["StorageMaintenance:MaximumRunMinutes"] = value
        });

        Assert.True(Validate(options).Succeeded);
        Assert.Equal(TimeSpan.FromMinutes(minutes), options.RunTimeLimit);
    }

    [Fact]
    public void Binding_UnknownMode_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Bind(new Dictionary<string, string?>
        {
            ["StorageMaintenance:Mode"] = "Delete"
        }));
    }

    [Fact]
    public void Binding_UnknownKey_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Bind(new Dictionary<string, string?>
        {
            ["StorageMaintenance:Bogus"] = "1"
        }));
    }

    private static StorageMaintenanceOptions Bind(Dictionary<string, string?> values)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var options = new StorageMaintenanceOptions();
        configuration
            .GetSection(StorageMaintenanceOptions.SectionName)
            .Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        return options;
    }

    private static ValidateOptionsResult Validate(StorageMaintenanceOptions options) =>
        new StorageMaintenanceOptionsValidator().Validate(Options.DefaultName, options);

    [Theory]
    [InlineData(null, true)]
    [InlineData("ReportOnly", true)]
    [InlineData("enforce", true)]
    [InlineData("ReportOnly, Enforce", false)]
    [InlineData("Enforce,ReportOnly", false)]
    [InlineData("1", false)]
    [InlineData("0", false)]
    [InlineData(" Enforce ", false)]
    [InlineData("", false)]
    public void IsValidModeValue_AcceptsOnlyExactModeNames(string? rawValue, bool expected)
    {
        Assert.Equal(expected, StorageMaintenanceOptionsValidator.IsValidModeValue(rawValue));
    }
}
