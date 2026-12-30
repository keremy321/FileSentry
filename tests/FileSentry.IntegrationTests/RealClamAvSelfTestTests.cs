using System.Diagnostics;
using System.Net;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace FileSentry.IntegrationTests;

// The delivered ClamAV with one thing broken at a time, and the complete API. Mostly only its daily signatures are
// loaded, which is faster and contains the EICAR signature.
[Collection(ClamAvContainerCollection.Name)]
public sealed class RealClamAvSelfTestTests(
    ClamAvContainerFixture signatures,
    AuthenticationApiFactory factory,
    ITestOutputHelper output)
    : IClassFixture<AuthenticationApiFactory>, IAsyncLifetime
{
    private const int ClamAvPort = 3310;
    private const string Settings = "/etc/clamav/clamd.conf";

    private const string LoadAllSignatures = "ln -s /var/lib/clamav/main.c?d /tmp/signatures/";

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private IContainer? _container;

    public async Task InitializeAsync()
    {
        // The volume has the signatures as soon as the shared container runs.
        Assert.NotEqual(0, signatures.Port);
        await _context.ResetAsync();
        _container = ClamAvContainerFixture
            .CreateContainer(
                withSignatures: true,
                "sh",
                "-c",
                $"""
                mkdir /tmp/signatures
                ln -s /var/lib/clamav/daily.c?d /tmp/signatures/
                cp /var/lib/clamav/filesentry.* /tmp/signatures/
                cp -r /tmp/signatures /tmp/complete
                chmod -R a+rX /tmp/signatures
                sed -i '/^DatabaseDirectory /d' {Settings}
                echo 'DatabaseDirectory /tmp/signatures' >> {Settings}
                cp {Settings} /tmp/right.conf
                while true; do
                  [ -e /tmp/stopped ] || clamd --foreground
                  sleep 0.1
                done
                """)
            .WithEnvironment(ClamAvContainerFixture.ReadLimitsOfDefaultDeployment())
            .WithPortBinding(ClamAvPort, assignRandomHostPort: true)
            .WithCreateParameterModifier(BindPortsToLoopback)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("clamdcheck.sh"))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await _container.StartAsync(timeout.Token);
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task WrongSettingAtTheStart_NothingBecomesClean_UntilItIsRepaired()
    {
        await StopClamAvAsync();
        await StartClamAvAsync($"sed -i 's/^AlertExceedsMax .*/AlertExceedsMax no/' {Settings}");
        FileRecord file = await _context.InsertWaitingAsync("harmless");
        await using WebApplicationFactory<Program> host = CreateHost();

        await AssertFailsAsync(host, "limits", file);

        await StopClamAvAsync();
        await StartClamAvAsync($"cat /tmp/right.conf > {Settings}");
        await WaitForStatusAsync(file.Id, FileRecordStatus.Clean);
        Assert.Equal(1, await _context.CountScanAttemptsAsync(file.Id));
    }

    // One start of ClamAV after the other, so that all of them share the container and the API.
    [Fact]
    public async Task BrokenWhileTheApiRuns_NothingBecomesClean_UntilItIsRepaired()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        FileRecord before = await _context.InsertWaitingAsync("harmless");
        await WaitForStatusAsync(before.Id, FileRecordStatus.Clean);

        foreach ((string breaking, string check) in new[]
        {
            ($"sed -i 's/^AlertExceedsMax .*/AlertExceedsMax no/' {Settings}", "limits"),
            // The default of ClamAV, as with a Compose file from before v1.2.2.
            ($"sed -i '/^DisableCache /d' {Settings}", "cache"),
            ($"echo 'ScanPDF no' >> {Settings}", "pdf"),
            ("rm /tmp/signatures/filesentry.*", "cab")
        })
        {
            await StopClamAvAsync();
            FileRecord harmless = await _context.InsertWaitingAsync($"harmless, {check}");
            FileRecord eicar = await _context.InsertWaitingAsync(string.Concat(
                "X5O!P%@AP[4\\PZX54(P^)7CC)7}$", "EICAR-STANDARD-ANTIVIRUS-TEST-FILE", "!$H+H*"));
            await StorageMaintenanceTestContext.WaitUntilAsync(() => !selfTest.HasValidPass, "the outage is noticed");
            await StartClamAvAsync(breaking);

            await AssertFailsAsync(host, check, harmless, eicar);

            await StopClamAvAsync();
            await StartClamAvAsync($"cat /tmp/right.conf > {Settings}; cp /tmp/complete/filesentry.* /tmp/signatures/");
            await WaitForStatusAsync(harmless.Id, FileRecordStatus.Clean);
            await WaitForStatusAsync(eicar.Id, FileRecordStatus.Infected);
            Assert.Equal(1, await _context.CountScanAttemptsAsync(harmless.Id));
            Assert.Equal(1, await _context.CountScanAttemptsAsync(eicar.Id));
            Assert.False(selfTest.HasFailed);
        }
    }

    // Without one of our files, ClamAV skips content without a report. WrongAnswer_StopsAllFiles_UntilATestPasses shows for
    // each check that no file becomes Clean then.
    [Fact]
    public async Task EachMissingFileOfFileSentry_FailsAtLeastOneCheck()
    {
        ClamAvClient client = CreateClient();
        var failed = new Dictionary<string, string>();
        foreach (string file in new[] { "none", "cdb", "ldb", "ftm", "ndb", "cfg" })
        {
            await StopClamAvAsync();
            await StartClamAvAsync(
                $"cp /tmp/complete/filesentry.* /tmp/signatures/; rm -f /tmp/signatures/filesentry.{file}");
            var checks = new List<string>();
            foreach (ClamAvSelfTestCheck check in ClamAvSelfTestCheck.All)
            {
                string? answer = await client.ScanSmallContentAsync(check.Content, default);
                Assert.NotNull(answer);
                if (!check.IsExpected(answer))
                {
                    Assert.Equal("stream: OK", answer);
                    checks.Add(check.Name);
                }
            }

            failed[file] = string.Join(' ', checks);
        }

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["none"] = "",
                ["cdb"] = "container",
                ["ldb"] = "cab chm 7z egg types page",
                ["ftm"] = "types image",
                ["ndb"] = "image",
                ["cfg"] = "page"
            },
            failed);
    }

    // Nothing connects to ClamAV while it restarts, and the last test is recent. Only the time that ClamAV needs to start
    // shows that a new test is necessary, so all signatures are loaded here, like in a deployment.
    [Fact]
    public async Task RestartWithAWrongSettingWhileIdle_NothingBecomesClean()
    {
        await StopClamAvAsync();
        await StartClamAvAsync(LoadAllSignatures);
        await using WebApplicationFactory<Program> host = CreateHost();
        var availability = host.Services.GetRequiredService<ClamAvAvailability>();
        FileRecord before = await _context.InsertWaitingAsync("harmless");
        await WaitForStatusAsync(before.Id, FileRecordStatus.Clean);
        ClamAvCheck? lastCheck = availability.LastCheck;
        await StopClamAvAsync();
        long started = Stopwatch.GetTimestamp();
        await StartClamAvAsync($"sed -i 's/^AlertExceedsMax .*/AlertExceedsMax no/' {Settings}");
        TimeSpan start = Stopwatch.GetElapsedTime(started);
        output.WriteLine($"ClamAV started in {start.TotalSeconds:0.0} s");
        Assert.True(start > 2 * ClamAvSelfTest.MaximumSilence, $"ClamAV started in {start.TotalSeconds:0.0} s.");
        Assert.Same(lastCheck, availability.LastCheck);

        FileRecord file = await _context.InsertWaitingAsync("harmless, after the restart");

        await AssertFailsAsync(host, "limits", file);
    }

    // docs/architecture.md has the results, and docs/deployment.md the names. With all signatures, like in a deployment. CI
    // computers are slower, and other tests can run at the same time.
    [Fact]
    public async Task Cost_IsSmall()
    {
        await StopClamAvAsync();
        await StartClamAvAsync(LoadAllSignatures);
        ClamAvClient client = CreateClient();
        var answers = new HashSet<string?>();
        var times = new List<double>();
        for (int round = 0; round < 20; round++)
        {
            long started = Stopwatch.GetTimestamp();
            foreach (ClamAvSelfTestCheck check in ClamAvSelfTestCheck.All)
            {
                string? answer = await client.ScanSmallContentAsync(check.Content, default);
                Assert.True(check.IsExpected(answer), $"{check.Name}: {answer}");
                answers.Add(answer);
            }

            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        times.Sort();
        output.WriteLine(string.Join(Environment.NewLine, answers));
        output.WriteLine(
            $"{ClamAvSelfTestCheck.All.Sum(check => check.Content.Length)} bytes, "
            + $"median {times[times.Count / 2]:0} ms, maximum {times[^1]:0} ms");
        Assert.InRange(times[times.Count / 2], 0, 1000);
    }

    private async Task AssertFailsAsync(
        WebApplicationFactory<Program> host,
        string check,
        params FileRecord[] files)
    {
        var selfTest = host.Services.GetRequiredService<ClamAvSelfTest>();
        await StorageMaintenanceTestContext.WaitUntilAsync(() => selfTest.HasFailed, $"the check {check} fails");
        // Long enough for several more tries of the worker.
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.True(selfTest.HasFailed);
        Assert.Contains(factory.LogMessages, message =>
            message.StartsWith($"ClamAV failed its self-test at the check {check}: ", StringComparison.Ordinal));
        using HttpClient client = host.CreateClient();
        using HttpResponseMessage ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        foreach (FileRecord file in files)
        {
            FileRecord waiting = (await _context.LoadRecordAsync(file.Id))!;
            Assert.Equal(FileRecordStatus.PendingScan, waiting.Status);
            Assert.Equal(0, waiting.ScanAttemptCount);
            Assert.True(File.Exists(_context.QuarantinePath(file.Id)));
        }
    }

    private async Task StopClamAvAsync()
    {
        await ExecuteAsync("touch /tmp/stopped; killall clamd; while pidof clamd; do sleep 0.1; done");
    }

    private async Task StartClamAvAsync(string change)
    {
        await ExecuteAsync($"{change}; rm /tmp/stopped; until clamdcheck.sh; do sleep 0.2; done");
    }

    private async Task ExecuteAsync(string script)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        ExecResult result = await _container!.ExecAsync(["sh", "-c", script], timeout.Token);
        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    private ClamAvClient CreateClient() => new(Options.Create(new ClamAvOptions
    {
        Host = _container!.Hostname,
        Port = _container.GetMappedPublicPort(ClamAvPort)
    }));

    private WebApplicationFactory<Program> CreateHost() => factory.WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClamAV:Port"] = _container!.GetMappedPublicPort(ClamAvPort).ToString(),
            ["ScannerWorker:Enabled"] = "true",
            ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
        })));

    private async Task WaitForStatusAsync(Guid fileId, FileRecordStatus status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while ((await _context.LoadRecordAsync(fileId))!.Status != status)
        {
            await Task.Delay(100, timeout.Token);
        }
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
