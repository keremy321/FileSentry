using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// The container runs with ConcurrentDatabaseReload no: while it loads signatures, it accepts
// connections but answers nothing.
[Collection(ClamAvContainerCollection.Name)]
public sealed class BlockingReloadTests(ClamAvContainerFixture clamAv, AuthenticationApiFactory factory)
    : IClassFixture<AuthenticationApiFactory>
{
    [Fact]
    public async Task FilesWaitDuringTheReload_AndEndWithTheirRealResult()
    {
        var context = new StorageMaintenanceTestContext(factory);
        await context.ResetAsync();
        // One attempt and a scan time shorter than the reload: a claim during the reload would fail.
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClamAV:Port"] = clamAv.Port.ToString(),
                ["ClamAV:TimeoutSeconds"] = "1",
                ["ClamAV:ScanTimeoutSeconds"] = "3",
                ["ScannerWorker:Enabled"] = "true",
                ["ScannerWorker:MaximumAttempts"] = "1",
                ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
            })));
        var availability = host.Services.GetRequiredService<ClamAvAvailability>();
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => availability.LastCheck is { IsAvailable: true },
            "the worker checked ClamAV");
        var client = new ClamAvClient(Options.Create(new ClamAvOptions
        {
            Host = clamAv.Host,
            Port = clamAv.Port,
            TimeoutSeconds = 1
        }));
        await clamAv.ReloadSignaturesAsync();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            // The first check without an answer proves that the reload blocks.
            while (await client.PingAsync(timeout.Token))
            {
            }
        }

        FileRecord clean = await context.InsertWaitingAsync("clean content during a reload");
        FileRecord infected = await context.InsertWaitingAsync(
            string.Concat("X5O!P%@AP[4\\PZX54(P^)7CC)7}$", "EICAR-STANDARD-ANTIVIRUS-TEST-FILE", "!$H+H*"));
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => availability.LastCheck is { IsAvailable: false },
            "the worker noticed the reload");

        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
        {
            while (await IsWaitingAsync(clean.Id) || await IsWaitingAsync(infected.Id))
            {
                await Task.Delay(100, timeout.Token);
            }
        }

        Assert.Equal(FileRecordStatus.Clean, (await context.LoadRecordAsync(clean.Id))!.Status);
        FileRecord detected = (await context.LoadRecordAsync(infected.Id))!;
        Assert.Equal(FileRecordStatus.Infected, detected.Status);
        Assert.Contains("Eicar", detected.DetectionName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await context.CountScanAttemptsAsync(clean.Id));
        Assert.Equal(1, await context.CountScanAttemptsAsync(infected.Id));
        Assert.True(availability.LastCheck!.IsAvailable);

        async Task<bool> IsWaitingAsync(Guid fileId) =>
            (await context.LoadRecordAsync(fileId))!.Status is FileRecordStatus.PendingScan or FileRecordStatus.Scanning;
    }
}
