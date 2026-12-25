using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageMaintenanceStartupTests(AuthenticationApiFactory factory)
{
    [Theory]
    [InlineData("MinimumAgeMinutes", "14", "StorageMaintenance:MinimumAgeMinutes must be between 15 and 10080.")]
    [InlineData("MaximumActionsPerPass", "0", "StorageMaintenance:MaximumActionsPerPass must be between 1 and 10000.")]
    [InlineData("MaximumActionsPerPass", "10001", "StorageMaintenance:MaximumActionsPerPass must be between 1 and 10000.")]
    [InlineData("IntervalMinutes", "4", "StorageMaintenance:IntervalMinutes must be between 5 and 10080.")]
    [InlineData("MaximumRunMinutes", "0", "StorageMaintenance:MaximumRunMinutes must be between 1 and 1440.")]
    [InlineData("StartupDelaySeconds", "-1", "StorageMaintenance:StartupDelaySeconds must be between 0 and 86400.")]
    [InlineData("ScanFailedRetentionDays", "-1", "StorageMaintenance:ScanFailedRetentionDays must be 0 (disabled) or between 1 and 3650.")]
    [InlineData("DeletedRecordRetentionDays", "3651", "StorageMaintenance:DeletedRecordRetentionDays must be 0 (disabled) or between 1 and 3650.")]
    [InlineData("Mode", "2", "StorageMaintenance:Mode must be ReportOnly or Enforce.")]
    public void OutOfRangeValues_FailStartupNamingTheKey(string key, string value, string expected)
    {
        using WebApplicationFactory<Program> host = WithSetting($"StorageMaintenance:{key}", value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(() => _ = host.Services);

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("StorageMaintenance:Mode", "Delete", "StorageMaintenance:Mode")]
    [InlineData("StorageMaintenance:Bogus", "true", "Bogus")]
    [InlineData("StorageMaintenance:MinimumAgeMinutes", "soon", "StorageMaintenance:MinimumAgeMinutes")]
    public void UnknownModesKeysAndMalformedValues_FailStartup(string key, string value, string expected)
    {
        using WebApplicationFactory<Program> host = WithSetting(key, value);

        InvalidOperationException exception = Assert.ThrowsAny<InvalidOperationException>(() => _ = host.Services);

        Assert.Contains(expected, exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ReportOnly, Enforce")]
    [InlineData("Enforce,ReportOnly")]
    [InlineData("ReportOnly|Enforce")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData(" Enforce")]
    [InlineData("")]
    public void AmbiguousOrNumericModes_FailStartup(string value)
    {
        // The enum binder maps several of these to Enforce; destructive mode must be explicit.
        using WebApplicationFactory<Program> host = WithSetting("StorageMaintenance:Mode", value);

        Exception exception = Assert.ThrowsAny<Exception>(() => _ = host.Services);

        Assert.Contains("StorageMaintenance:Mode", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ReportOnly", StorageMaintenanceMode.ReportOnly)]
    [InlineData("reportonly", StorageMaintenanceMode.ReportOnly)]
    [InlineData("Enforce", StorageMaintenanceMode.Enforce)]
    public void ExactModeNames_AreAccepted(string value, StorageMaintenanceMode expected)
    {
        using WebApplicationFactory<Program> host = WithSetting("StorageMaintenance:Mode", value);

        StorageMaintenanceOptions options = host.Services
            .GetRequiredService<IOptions<StorageMaintenanceOptions>>().Value;

        Assert.Equal(expected, options.Mode);
    }

    [Theory]
    [InlineData("switch", null)]
    [InlineData("variable", "1")]
    [InlineData("variable", "true")]
    public void DisabledFileLocking_FailsStartup(string source, string? variableValue)
    {
        // Process-wide settings: safe because this collection never runs in parallel.
        const string SwitchName = "System.IO.DisableFileLocking";
        const string VariableName = "DOTNET_SYSTEM_IO_DISABLEFILELOCKING";
        bool hadSwitch = AppContext.TryGetSwitch(SwitchName, out bool previousSwitch);
        string? previousVariable = Environment.GetEnvironmentVariable(VariableName);
        try
        {
            if (source == "switch")
            {
                AppContext.SetSwitch(SwitchName, true);
            }
            else
            {
                Environment.SetEnvironmentVariable(VariableName, variableValue);
            }

            using WebApplicationFactory<Program> host = WithSetting("StorageMaintenance:Enabled", "false");

            Exception exception = Assert.ThrowsAny<Exception>(() => _ = host.Services);

            Assert.Contains("FileSentry requires .NET file locking.", exception.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            AppContext.SetSwitch(SwitchName, hadSwitch && previousSwitch);
            Environment.SetEnvironmentVariable(VariableName, previousVariable);
        }
    }

    [Fact]
    public void BoundaryValues_AreAccepted_AndDefaultsAreReportOnlyWithRetentionDisabled()
    {
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["StorageMaintenance:Mode"] = "enforce",
                    ["StorageMaintenance:MinimumAgeMinutes"] = "15",
                    ["StorageMaintenance:MaximumActionsPerPass"] = "10000",
                    ["StorageMaintenance:ScanFailedRetentionDays"] = "3650",
                    ["StorageMaintenance:DeletedRecordRetentionDays"] = "1",
                    ["StorageMaintenance:StartupDelaySeconds"] = "86400",
                    ["StorageMaintenance:IntervalMinutes"] = "5"
                })));

        StorageMaintenanceOptions options = host.Services
            .GetRequiredService<IOptions<StorageMaintenanceOptions>>().Value;

        Assert.Equal(StorageMaintenanceMode.Enforce, options.Mode);
        Assert.Equal(10000, options.MaximumActionsPerPass);

        StorageMaintenanceOptions defaults = new();
        Assert.Equal(StorageMaintenanceMode.ReportOnly, defaults.Mode);
        Assert.Equal(0, defaults.ScanFailedRetentionDays);
        Assert.Equal(0, defaults.DeletedRecordRetentionDays);
    }

    private WebApplicationFactory<Program> WithSetting(string key, string value) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })));
}
