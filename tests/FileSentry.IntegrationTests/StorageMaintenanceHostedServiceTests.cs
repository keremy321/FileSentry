using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageMaintenanceHostedServiceTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Fact]
    public async Task EnabledInEnforceMode_RemovesAnOldOrphan_AndStopsWithTheHost()
    {
        Guid orphanId = Guid.NewGuid();
        string orphan = WriteFile(_context.QuarantinePath(orphanId), 4, Old);
        int stoppedBefore = CountLogs("Storage maintenance stopped.");
        StorageMaintenanceBackgroundService service;

        using (WebApplicationFactory<Program> host = WithMaintenance(new Dictionary<string, string?>
        {
            ["StorageMaintenance:Mode"] = "Enforce"
        }))
        {
            service = GetService(host);
            await WaitUntilAsync(() => !File.Exists(orphan), "the hosted service removed the orphan");
            Assert.False(service.ExecuteTask!.IsCompleted);
        }

        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AuditEventType.OrphanedStorageRemoved, Assert.Single(await _context.LoadAuditsAsync(orphanId)).EventType);
        Assert.Equal(stoppedBefore + 1, CountLogs("Storage maintenance stopped."));
    }

    [Fact]
    public async Task EnabledWithDefaults_IsReportOnly()
    {
        string orphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        int completedBefore = CountLogs("OrphanedFile=1");

        using WebApplicationFactory<Program> host = WithMaintenance([]);
        _ = GetService(host);
        await WaitUntilAsync(
            () => CountLogs("OrphanedFile=1") > completedBefore,
            "a report-only run completed");

        Assert.True(File.Exists(orphan));
        Assert.Empty(await _context.LoadAuditsAsync());
        Assert.Contains(factory.LogMessages, message => message.Contains(
            "started in ReportOnly mode", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disabled_NeverRuns()
    {
        string orphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);

        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["StorageMaintenance:Mode"] = "Enforce",
                    ["StorageMaintenance:StartupDelaySeconds"] = "0"
                })));
        StorageMaintenanceBackgroundService service = GetService(host);

        // ExecuteAsync returned immediately: nothing can run later.
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.True(File.Exists(orphan));
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Storage maintenance is disabled by configuration.", StringComparison.Ordinal));
    }

    private WebApplicationFactory<Program> WithMaintenance(Dictionary<string, string?> settings)
    {
        settings["StorageMaintenance:Enabled"] = "true";
        settings["StorageMaintenance:StartupDelaySeconds"] = "0";
        settings["StorageMaintenance:MinimumAgeMinutes"] = MinimumAgeMinutes.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        return factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings)));
    }

    // Resolving services starts the host and therefore its hosted services.
    private static StorageMaintenanceBackgroundService GetService(WebApplicationFactory<Program> host) =>
        host.Services.GetServices<IHostedService>().OfType<StorageMaintenanceBackgroundService>().Single();

    private int CountLogs(string fragment) =>
        factory.LogMessages.Count(message => message.Contains(fragment, StringComparison.Ordinal));
}
