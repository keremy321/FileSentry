using System.Net;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;

namespace FileSentry.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClamAvContainerCollection : ICollectionFixture<ClamAvContainerFixture>
{
    public const string Name = "Real ClamAV";
}

public sealed class ClamAvContainerFixture : IAsyncLifetime
{
    private const int ClamAvPort = 3310;
    private const string SignatureDirectory = "/var/lib/clamav";
    public const string CollisionSignatureName = "FileSentry.Test.Collision";

    // Other containers of the tests use the signatures too, so they are downloaded only once.
    private static readonly IVolume Signatures = new VolumeBuilder().Build();

    private readonly IContainer _container = new ContainerBuilder(TestContainerImages.ClamAv)
        .WithImagePullPolicy(TestContainerImages.PullPolicy)
        .WithEnvironment("CLAMD_STARTUP_TIMEOUT", "180")
        // A reload then blocks every answer, which the test of a blocking reload needs.
        .WithEnvironment("CLAMD_CONF_ConcurrentDatabaseReload", "no")
        .WithEnvironment(ReadLimitsOfDefaultDeployment())
        .WithEntrypoint(ReadEntrypointOfDefaultDeployment())
        .WithVolumeMount(Signatures, SignatureDirectory)
        // Finds only the second of the two harmless contents with the same MD5.
        .WithResourceMapping(
            Encoding.ASCII.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(IncompleteScanTests.SecondOfTheSameMd5))}:"
                + $"{IncompleteScanTests.SecondOfTheSameMd5.Length}:{CollisionSignatureName}:73\n"),
            FilePath.Of($"{SignatureDirectory}/collision-test.hsb"))
        .WithPortBinding(ClamAvPort, assignRandomHostPort: true)
        .WithCreateParameterModifier(BindPortsToLoopback)
        // The check of the port in Testcontainers can find a closed download instead of ClamAV. This one needs a real answer.
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilCommandIsCompleted("clamdcheck.sh"))
        .Build();

    public string ContainerId => _container.Id;

    public string Host => IPAddress.Loopback.ToString();

    public int Port => _container.GetMappedPublicPort(ClamAvPort);

    public async Task ReloadSignaturesAsync()
    {
        ExecResult result = await _container.ExecAsync(["clamdscan", "--reload"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    // The file is a "cvd" after a full download and a "cld" after an incremental update.
    public async Task<string> ReadDailySignatureHeaderAsync() =>
        (await _container.ExecAsync(["sh", "-c", "head -c 100 /var/lib/clamav/daily.c?d"])).Stdout;

    // The rules by which ClamAV recognizes a type, from its installed signatures and from the Compose file.
    public async Task<(string[][] Official, string[][] Own)> ReadTypeRulesAsync() =>
        (await ReadOfficialAsync("daily.ftm"), await ReadLinesAsync($"cat {SignatureDirectory}/filesentry.ftm"));

    // The settings that ClamAV sends with its signatures.
    public Task<string[][]> ReadOfficialSettingsAsync() => ReadOfficialAsync("daily.cfg");

    private Task<string[][]> ReadOfficialAsync(string name) =>
        ReadLinesAsync($"cd /tmp; sigtool --unpack {SignatureDirectory}/daily.c?d > /dev/null; cat {name}");

    private async Task<string[][]> ReadLinesAsync(string command)
    {
        ExecResult result = await _container.ExecAsync(["sh", "-ec", command]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split(':'))
            .ToArray();
    }

    public Task InitializeAsync() => _container.StartAsync();

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        await Signatures.DisposeAsync();
    }

    // Runs one command in the ClamAV service of the Compose file.
    public static ContainerBuilder CreateContainer(bool withSignatures, params string[] command)
    {
        ContainerBuilder builder = new ContainerBuilder(TestContainerImages.ClamAv)
            .WithImagePullPolicy(TestContainerImages.PullPolicy)
            .WithEntrypoint(ReadEntrypointOfDefaultDeployment())
            .WithCommand(command);
        return withSignatures ? builder.WithVolumeMount(Signatures, SignatureDirectory) : builder;
    }

    // The ClamAV service with deploy/docker-compose.low-resource.yml. The shell commands "prepare" run before it. The
    // signatures of the other containers are in /real, so that they can be copied. Testcontainers adds a second command
    // to the first one, so another command must be given here.
    public static ContainerBuilder CreateLowResourceContainer(string prepare, params string[] command) =>
        new ContainerBuilder(TestContainerImages.ClamAv)
            .WithImagePullPolicy(TestContainerImages.PullPolicy)
            .WithEnvironment("CLAMD_STARTUP_TIMEOUT", "180")
            .WithEnvironment(ReadLimitsOfDefaultDeployment())
            .WithEnvironment(ReadClamAvSettings("docker-compose.low-resource.yml"))
            .WithVolumeMount(Signatures, "/real", AccessMode.ReadOnly)
            .WithEntrypoint(["/bin/sh", "-ec", prepare + "\nexec \"$@\"", "prepare", .. ReadEntrypointOfDefaultDeployment()])
            .WithCommand(command)
            .WithPortBinding(ClamAvPort, assignRandomHostPort: true)
            .WithCreateParameterModifier(BindPortsToLoopback);

    // The tests of the limits are about the settings that are delivered, so they come from that file.
    private static Dictionary<string, string> ReadLimitsOfDefaultDeployment() =>
        ReadClamAvSettings("docker-compose.yml");

    private static Dictionary<string, string> ReadClamAvSettings(string composeFile) =>
        ReadRepositoryFile("deploy", composeFile)
            .Select(line => line.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && parts[0].StartsWith("CLAMD_CONF_", StringComparison.Ordinal))
            .ToDictionary(parts => parts[0], parts => parts[1].Trim('"'));

    // The start script is the only block of text in the file. In front of it are the shell and its options, on which every
    // stop of the script depends. It ends at the first line that is indented less, which must be its name. Without a name,
    // a command such as "clamscan" would be lost.
    public static string[] ReadEntrypointOfDefaultDeployment()
    {
        const string item = "      - ";
        string[] file = ReadComposeFile().ToArray();
        int scriptIndex = Array.IndexOf(file, item + "|");
        string[] shell = file[..scriptIndex]
            .Reverse()
            .TakeWhile(line => line != "    entrypoint:")
            .Select(line => line[item.Length..])
            .Reverse()
            .ToArray();
        string[] rest = file[(scriptIndex + 1)..];
        string[] script = rest
            .TakeWhile(line => line.StartsWith("        ", StringComparison.Ordinal))
            .Select(line => line.Trim().Replace("$$", "$", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal("exec /init \"$@\"", script[^1]);
        Assert.StartsWith("      - clamav ", rest[script.Length], StringComparison.Ordinal);
        return [.. shell, string.Join('\n', script), "clamav"];
    }

    // The only block of text in that file.
    public static string[] ReadCommandOfLowResourceProfile()
    {
        string[] rest = ReadRepositoryFile("deploy", "docker-compose.low-resource.yml")
            .SkipWhile(line => line != "      - |")
            .Skip(1)
            .ToArray();
        string[] script = rest
            .TakeWhile(line => line.Length == 0 || line.StartsWith("        ", StringComparison.Ordinal))
            .Select(line => line.Trim().Replace("$$", "$", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal("      - clamav", rest[script.Length]);
        return ["sh", "-euc", string.Join('\n', script), "clamav"];
    }

    private static IEnumerable<string> ReadComposeFile() => ReadRepositoryFile("deploy", "docker-compose.yml");

    public static IEnumerable<string> ReadRepositoryFile(params string[] path)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FileSentry.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadLines(Path.Combine([directory.FullName, .. path]));
    }

    // clamd has no authentication, and Testcontainers publishes ports on all interfaces.
    private static void BindPortsToLoopback(CreateContainerParameters parameters)
    {
        foreach (PortBinding binding in parameters.HostConfig!.PortBindings!.Values.SelectMany(bindings => bindings))
        {
            binding.HostIP = IPAddress.Loopback.ToString();
        }
    }
}
