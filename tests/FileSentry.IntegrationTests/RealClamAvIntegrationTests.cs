using System.Globalization;
using System.Text;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

[Collection(ClamAvContainerCollection.Name)]
public sealed class RealClamAvIntegrationTests(ClamAvContainerFixture fixture)
{
    [Fact]
    public async Task InStream_RealDaemon_ClassifiesCleanAndAssembledEicar()
    {
        var client = new ClamAvClient(Options.Create(new ClamAvOptions
        {
            Host = fixture.Host,
            Port = fixture.Port,
            TimeoutSeconds = 10,
            ScanTimeoutSeconds = 60,
            MaximumStreamSizeBytes = 10 * 1024 * 1024,
            StreamChunkSizeBytes = 64 * 1024
        }));

        ClamAvScanResult clean = await client.ScanAsync(
            new MemoryStream("FileSentry clean integration content"u8.ToArray()),
            default);
        ClamAvScanResult infected = await client.ScanAsync(
            new MemoryStream(AssembleEicarBytes()),
            default);

        Assert.Equal(ScanAttemptResult.Clean, clean.Result);
        Assert.NotNull(clean.ScannerVersion);
        Assert.Equal(ScanAttemptResult.Infected, infected.Result);
        Assert.Contains("Eicar", infected.DetectionName, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(infected.ScannerVersion);
    }

    // The container has downloaded its signatures, so their date is close to the one of today. A date in
    // another time zone or format would not pass.
    [Fact]
    public async Task Version_RealDaemon_HasTheVersionAndDateOfTheSignatures()
    {
        var client = new ClamAvClient(Options.Create(new ClamAvOptions
        {
            Host = fixture.Host,
            Port = fixture.Port,
            TimeoutSeconds = 30
        }));

        string? answer = await client.GetVersionAsync(default);

        ClamAvSignatures? signatures = ClamAvSignatures.Parse(answer, DateTimeOffset.UtcNow);
        Assert.True(signatures is not null, answer);
        Assert.InRange(signatures.Version, 28221, 100_000);
        // The header of the signatures has the same date with its time zone.
        Assert.Contains(
            signatures.BuiltAtUtc.ToString("'ClamAV-VDB:'dd MMM yyyy HH-mm '+0000:'", CultureInfo.InvariantCulture)
                + signatures.Version.ToString(CultureInfo.InvariantCulture) + ":",
            await fixture.ReadDailySignatureHeaderAsync(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Container_PublishesClamAvOnLoopbackOnly()
    {
        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig
            .GetDockerClientBuilder(Guid.NewGuid())
            .Build();

        ContainerInspectResponse container =
            await docker.Containers.InspectContainerAsync(fixture.ContainerId);

        PortBinding binding = Assert.Single(
            container.NetworkSettings!.Ports!.Values.Where(bindings => bindings is not null)
                .SelectMany(bindings => bindings));
        Assert.Equal("127.0.0.1", binding.HostIP);
        Assert.Equal(fixture.Port.ToString(CultureInfo.InvariantCulture), binding.HostPort);
    }

    private static byte[] AssembleEicarBytes()
    {
        string value = string.Concat(
            "X5O!P%@AP[4\\PZX54(P^)7CC)7}$",
            "EICAR-STANDARD-ANTIVIRUS-TEST-FILE",
            "!$H+H*");
        return Encoding.ASCII.GetBytes(value);
    }
}
