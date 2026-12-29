using System.IO.Compression;
using System.Text;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;

namespace FileSentry.IntegrationTests;

// What the start script of the ClamAV service in the Compose file does with the directory for temporary files.
[Collection(ClamAvContainerCollection.Name)]
public sealed class ClamAvTemporaryFilesTests
{
    private const string TemporaryDirectory = "/var/lib/clamav-temp";
    private const UnixFileModes Executable = UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute
        | UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute;

    private static readonly string[] Leftovers =
        ["20261228_101112-scantemp.0123456789/html-tmp.1/nocomment.html", "clamav-0123456789abcdef.tmp"];

    private static readonly string[] OtherFiles = ["clamav-notes.txt", "other/clamav-1.tmp", "backup.tmp"];

    [Fact]
    public async Task ServiceStart_DeletesOnlyTheLeftoversOfClamAv()
    {
        await using IContainer container = CreateWithFiles().Build();

        Assert.Equal(OtherFiles.Order(StringComparer.Ordinal), await RunAndListFilesAsync(container));
    }

    // For example "clamscan" from the upgrade guide, while the service scans uploads.
    [Fact]
    public async Task Command_DeletesNothing()
    {
        await using IContainer container = CreateWithFiles("/init").Build();

        Assert.Equal(
            Leftovers.Concat(OtherFiles).Order(StringComparer.Ordinal),
            await RunAndListFilesAsync(container));
    }

    // The second container can also be "clamscan". Each one has a file with its own name while it runs.
    [Theory]
    [InlineData]
    [InlineData("clamscan")]
    public async Task Restart_DoesNotDeleteTheFilesOfAnotherContainer(params string[] secondCommand)
    {
        const string script = $"trap 'exit 0' TERM; touch {TemporaryDirectory}/clamav-$HOSTNAME.tmp; sleep 300 & wait";
        await using IVolume volume = new VolumeBuilder().Build();
        await using IContainer first = WithOwnInit(script).WithVolumeMount(volume, TemporaryDirectory).WithHostname("first").Build();
        await using IContainer second = WithOwnInit(script, secondCommand)
            .WithVolumeMount(volume, TemporaryDirectory).WithHostname("second").Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await first.StartAsync(timeout.Token);
        await WaitForFileAsync(first, "first");
        await second.StartAsync(timeout.Token);
        await WaitForFileAsync(second, "second");

        await first.StopAsync(timeout.Token);
        await second.ExecAsync(["rm", $"{TemporaryDirectory}/clamav-first.tmp"], timeout.Token);
        await first.StartAsync(timeout.Token);
        await WaitForFileAsync(first, "first");
        Assert.True(await HasFileAsync(first, "second"));

        // Alone again, it deletes what the other one left behind.
        await second.StopAsync(timeout.Token);
        await first.StopAsync(timeout.Token);
        await first.StartAsync(timeout.Token);
        await WaitForFileAsync(first, "first");
        Assert.False(await HasFileAsync(first, "second"));

        async Task WaitForFileAsync(IContainer container, string name)
        {
            while (!await HasFileAsync(container, name))
            {
                await Task.Delay(100, timeout.Token);
            }
        }

        async Task<bool> HasFileAsync(IContainer container, string name) =>
            (await container.ExecAsync(["test", "-f", $"{TemporaryDirectory}/clamav-{name}.tmp"], timeout.Token)).ExitCode == 0;
    }

    [Fact]
    public async Task ClamAv_UsesTheDirectory_WhichOnlyItCanOpen_AlsoAfterARestart()
    {
        await using IContainer container = WithOwnInit(
            $"grep -h '^TemporaryDirectory ' /etc/clamav/clamd.conf; stat -c '%U %a' {TemporaryDirectory}").Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        for (int start = 0; start < 2; start++)
        {
            await container.StartAsync(timeout.Token);
            Assert.Equal(0, await container.GetExitCodeAsync(timeout.Token));
        }

        (string output, _) = await container.GetLogsAsync(timestampsEnabled: false, ct: timeout.Token);
        string[] expected = [$"TemporaryDirectory {TemporaryDirectory}", "clamav 700"];
        Assert.Equal([.. expected, .. expected], SplitLines(output));
    }

    // clamscan reports nothing if it could not unpack a document. So the script stops it, before or during the scan.
    [Theory]
    [InlineData(100)]
    [InlineData(1100)]
    public async Task ScanCommandOfTheUpgradeGuide_IsStopped_WithTooLittleSpace(int sizeMiB)
    {
        await using IContainer container = ClamAvContainerFixture
            .CreateContainer(withSignatures: true, IncompleteScanTests.ReadScanCommandOfTheUpgradeGuide())
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.Tmpfs =
                new Dictionary<string, string> { [TemporaryDirectory] = $"size={sizeMiB}m" })
            .WithResourceMapping(CreateLargeArchive(), FilePath.Of("/scan/large"))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await container.StartAsync(timeout.Token);

        long exitCode = await container.GetExitCodeAsync(timeout.Token);

        (string output, string errors) = await container.GetLogsAsync(ct: timeout.Token);
        Assert.Equal(143, exitCode); // ended by SIGTERM
        Assert.Contains("STOPPED: too little disk space", errors, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN SUMMARY", output, StringComparison.Ordinal);
    }

    // For example because the volume became read-only while clamscan loads its signatures. The free space is then still enough.
    // Without special rights, a test cannot make a volume read-only, so a file takes the place of the directory.
    [Fact]
    public async Task ScanCommand_IsStopped_WhenTheDirectoryCannotBeWrittenAnymore()
    {
        await using IContainer container = WithOwnInit(
            "trap 'exit 143' TERM; touch /tmp/started; sleep 20 & wait; echo SCAN SUMMARY", "clamscan").Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);
        while ((await container.ExecAsync(["test", "-f", "/tmp/started"], timeout.Token)).ExitCode != 0)
        {
            await Task.Delay(100, timeout.Token);
        }

        // Until now, the script has no reason to stop it.
        await Task.Delay(1000, timeout.Token);
        ExecResult change = await container.ExecAsync(
            ["sh", "-c", $"mv {TemporaryDirectory} /tmp/moved && touch {TemporaryDirectory}"], timeout.Token);
        Assert.True(change.ExitCode == 0, change.Stderr);

        long exitCode = await container.GetExitCodeAsync(timeout.Token);

        (string output, string errors) = await container.GetLogsAsync(ct: timeout.Token);
        Assert.Equal(143, exitCode);
        Assert.Contains("STOPPED: ", errors, StringComparison.Ordinal);
        Assert.DoesNotContain("SCAN SUMMARY", output, StringComparison.Ordinal);
    }

    // Harmless, and 200 MiB when it is unpacked.
    private static byte[] CreateLargeArchive()
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        {
            using Stream entry = archive.CreateEntry("large.txt", CompressionLevel.Fastest).Open();
            byte[] block = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("harmless text\n", 1 << 16)));
            for (int written = 0; written < 200 * 1024 * 1024; written += block.Length)
            {
                entry.Write(block);
            }
        }

        return output.ToArray();
    }

    private static ContainerBuilder CreateWithFiles(params string[] command) => Leftovers.Concat(OtherFiles).Aggregate(
        WithOwnInit($"cd {TemporaryDirectory}; find . -type f | sed 's|^./||'", command),
        (builder, name) => builder.WithResourceMapping("x"u8.ToArray(), FilePath.Of($"{TemporaryDirectory}/{name}")));

    // The signatures are only imitated, and this script runs in place of the one that starts ClamAV.
    private static ContainerBuilder WithOwnInit(string script, params string[] command) =>
        ClamAvContainerFixture.CreateContainer(withSignatures: false, command)
            .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/main.cvd"))
            .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/daily.cvd"))
            .WithResourceMapping(Encoding.ASCII.GetBytes($"#!/bin/sh\n{script}\n"), FilePath.Of("/init"), fileMode: Executable);

    private static async Task<string[]> RunAndListFilesAsync(IContainer container)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);
        long exitCode = await container.GetExitCodeAsync(timeout.Token);
        (string output, string errors) = await container.GetLogsAsync(timestampsEnabled: false, ct: timeout.Token);
        Assert.True(exitCode == 0, errors);
        return [.. SplitLines(output).Order(StringComparer.Ordinal)];
    }

    private static string[] SplitLines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
