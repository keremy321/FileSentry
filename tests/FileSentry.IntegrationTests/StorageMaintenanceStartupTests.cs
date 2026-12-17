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
