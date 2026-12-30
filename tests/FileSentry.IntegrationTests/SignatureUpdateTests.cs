using System.Globalization;
using System.IO.Pipelines;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// The signature update of deploy/docker-compose.low-resource.yml, with the real ClamAV of the image. A complete set
// needs 1 GB of memory and 20 seconds for each start, so most tests use only the small file "bytecode", which has a valid
// signature, under the names of the others. scripts/test-low-resource.sh uses the complete set.
[Collection(ClamAvContainerCollection.Name)]
public sealed class SignatureUpdateTests(AuthenticationApiFactory factory) : IClassFixture<AuthenticationApiFactory>
{
    private const string NewSignatures = "ClamAV uses new signatures:";
    private const string RejectedSignatures = "These new signatures did not pass their test";
    private const string RememberedSignatures = "The new signatures did not pass their test before.";
    private const string FailedUpdate = "The update of the signatures failed. ClamAV keeps the ones it has.";

    // Ends the pause until the next update.
    private const string UpdateNow = "pkill -xf 'sleep 86400'";

    // The first start gets two small official files. /sets/download is what an update does, at first nothing.
    private const string SmallSet =
        """
        if [ ! -e /sets ]; then
          mkdir /sets
          cp /real/bytecode.cvd /var/lib/clamav/main.cvd
          cp /real/bytecode.cvd /var/lib/clamav/daily.cvd
          echo '44d88612fea8a8f36de82e1278abb02f:68:Eicar-Small' > /var/lib/clamav/eicar.hdb
          printf '%s' 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE' '!$H+H*' > /sets/malware
          : > /sets/download

          # Usage: change_version <file> <version>. The header then does not match the content, so ClamAV refuses it.
          cat > /sets/functions << 'END'
        change_version() {
          old="$(head -c 100 "$1" | cut -d : -f 3)"
          { head -c 100 "$1" | sed "s/:$old:/:$2:/"; tail -c +101 "$1"; } > /sets/changed
          cat /sets/changed > "$1"
        }
        END

          # Usage: scan [seconds]. Sends the malware through the port, the second half after some seconds. It is 68 bytes,
          # "\104", or two times 34, "\42".
          cat > /sets/scan << 'END'
        { printf 'zINSTREAM\0\0\0\0\42'; head -c 34 /sets/malware; sleep "${1:-0}"
          printf '\0\0\0\42'; tail -c 34 /sets/malware; printf '\0\0\0\0'; } | nc 127.0.0.1 3310 2>&1 | tr -d '\0'
        echo
        END

        """;

    private const string FakeFreshclam =
        """
          mv /usr/bin/freshclam /sets/freshclam
          cat > /usr/bin/freshclam << 'END'
        #!/bin/sh
        for argument in "$@"; do case "$argument" in --datadir=*) next="${argument#*=}" ;; esac; done
        [ -n "$next" ] || { echo 'unexpected download'; exit 1; }
        . /sets/functions
        . /sets/download
        echo 'main.cvd database is up-to-date (version: 1)'
        echo 'daily.cvd updated (version: 1)'
        END
          chmod 755 /usr/bin/freshclam
        fi
        """;

    // The script contains only what the image does not do, so it depends on the image. If this test fails after a new
    // ClamAV version: compare /init with the script in docker-compose.low-resource.yml. /init must still apply the
    // settings from the environment and run a given command. What it does for ClamAV and freshclam, such as their
    // options, belongs into the script too. The other tests show whether the commands of the image still do their part.
    [Fact]
    public async Task ImageParts_AreTheOnesThatTheScriptWasWrittenFor()
    {
        await using IContainer container = ClamAvContainerFixture.CreateContainer(
            withSignatures: true,
            "sh",
            "-c",
            """
            sha256sum /init /usr/local/bin/clamdcheck.sh
            grep -hv -e '^#' -e '^$' -e '^MaxScanSize ' /etc/clamav/clamd.conf /etc/clamav/freshclam.conf
            """).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);
        await container.GetExitCodeAsync(timeout.Token);

        (string output, _) = await container.GetLogsAsync(timestampsEnabled: false, ct: timeout.Token);
        Assert.Equal(
            """
            4034f6d63ee6c1d1ed3686733b5722f4b19055b623c82843927613f4e2f7c641  /init
            dfc5b8265ff324e43f5eac506a532562232834531052e881c1b8bb6deea6b086  /usr/local/bin/clamdcheck.sh
            LogFile /var/log/clamav/clamd.log
            LogTime yes
            LocalSocket /tmp/clamd.sock
            LocalSocket /tmp/clamd.sock
            TCPSocket 3310
            User clamav
            TemporaryDirectory /var/lib/clamav-temp
            UpdateLogFile /var/log/clamav/freshclam.log
            DatabaseOwner clamav
            DatabaseMirror database.clamav.net
            ScriptedUpdates yes
            NotifyClamd /etc/clamav/clamd.conf
            """,
            output.Trim());
    }

    // The real freshclam downloads the real daily signatures from a small server in the container.
    [Fact]
    public async Task NewSignatures_AreUsed_WithTheSameProtectionAsBefore()
    {
        await using IContainer container = CreateContainer(
            SmallSet
            + """
                mkdir /mirror
                cp /real/daily.c?d /real/bytecode.cvd /mirror/
                cp /real/bytecode.cvd /mirror/main.cvd
              fi
              nc -lk -p 8080 -e /signature-mirror.sh &
              """,
            withMirror: true);
        await container.StartAsync();
        await WaitForLogAsync(container, "There were no scans for");

        string log = await ReadLogAsync(container);
        Assert.Matches($"{NewSignatures} main [0-9]+ daily [0-9]{{5}} bytecode [0-9]+", log);
        // Every start has its own limit, the test of freshclam did not load the signatures, and nothing is left.
        long[] sizes = Regex.Matches(log, "Global size limit set to ([0-9]+) bytes")
            .Select(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(2, sizes.Length);
        Assert.All(sizes, size => Assert.InRange(size, 399L * 1024 * 1024, (400L * 1024 * 1024) - 1));
        Assert.NotEqual(sizes[0], sizes[1]);
        Assert.Equal(
            $"bytecode.cvd daily.cvd eicar.hdb {string.Join(' ', ReadRuleFiles())} freshclam.dat main.cvd",
            await RunAsync(container, "ls /var/lib/clamav | sed 's/daily.cld/daily.cvd/' | xargs"));
        Assert.Equal("TestDatabases no", await RunAsync(container, "grep '^TestDatabases\\|^NotifyClamd' /tmp/freshclam.conf"));

        byte[] malware = IncompleteScanTests.CreateZip(("test.com", IncompleteScanTests.AssembleEicarBytes()));
        ClamAvClient client = CreateClient(container);
        ClamAvScanResult result = await ScanAsync("docx", 150, []);
        Assert.True(result.Result == ScanAttemptResult.Clean, result.ToString());
        result = await ScanAsync("docx", 101, malware);
        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("docx", 401, malware));
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("pdf", 401, []));
        byte[] cabinet = IncompleteScanTests.CreateCabinet(("x.txt", 0, "harmless"u8.ToArray()));
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("docx", 0, cabinet));
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("png-direct", 0, cabinet));

        // The rest of our own rules: content that looks like two types (ldb), an image that ClamAV would skip (ndb), a type
        // that ClamAV does not scan (ftm), and the original text of a web page (cfg).
        byte[] page = System.Text.Encoding.ASCII.GetBytes($"<html><body>{new string('x', 5000)}</body></html>\n");
        byte[] twoTypes = new byte[512];
        page.AsSpan(0, 200).CopyTo(twoTypes);
        "ustar"u8.CopyTo(twoTypes.AsSpan(257));
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("docx", 0, twoTypes));
        string image = Regex.Match(ClamAvContainerFixture.ReadEntrypointOfDefaultDeployment()[2], "image=([0-9a-f]{64})\n").Groups[1].Value;
        IncompleteScanTests.AssertNotCompleted(await ScanAsync("docx", 0, Convert.FromHexString(image)));
        result = await ScanAsync("docx", 0, [.. "ID3"u8, .. malware]);
        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
        result = await ScanAsync("docx", 0, [.. page, .. malware]);
        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());

        async Task<ClamAvScanResult> ScanAsync(string format, int fillerMiB, byte[] content) =>
            await client.ScanAsync(new MemoryStream(IncompleteScanTests.CreateUpload(format, fillerMiB, content)), default);
    }

    // freshclam ends without an error then, and has replaced only one of the files.
    [Fact]
    public async Task DownloadOfOnlyAPart_ChangesNothing_AndTheServerGetsItsPause()
    {
        await using IContainer container = CreateContainer(
            SmallSet
            + """
                mkdir /mirror
                cp /real/daily.c?d /real/bytecode.cvd /mirror/
                touch /mirror/main.cvd.limited
              fi
              nc -lk -p 8080 -e /signature-mirror.sh &
              """,
            withMirror: true);
        await container.StartAsync();
        await WaitForLogAsync(container, FailedUpdate);
        Assert.Matches("daily.c[lv]d updated", await ReadLogAsync(container));

        await RunAsync(container, UpdateNow);
        await WaitForLogAsync(container, "You are still on cool-down", FailedUpdate, FailedUpdate);
        await container.StopAsync();
        await container.StartAsync();
        await WaitForLogAsync(container, "You are still on cool-down", "You are still on cool-down");
        await WaitForLogAsync(container, FailedUpdate, FailedUpdate, FailedUpdate);

        Assert.DoesNotContain(NewSignatures, await ReadLogAsync(container), StringComparison.Ordinal);
        Assert.Equal("same", await RunAsync(container, "cmp /real/bytecode.cvd /var/lib/clamav/daily.cvd && echo same"));
        await AssertScansAsync(container);
    }

    // Nobody may get an answer from a ClamAV that has not passed its test.
    [Fact]
    public async Task BrokenSignatures_AreReplacedByTheOldOnes_AndNotTriedAgain()
    {
        await using IContainer container = CreateContainer(SmallSet + FakeFreshclam);
        await container.StartAsync();
        await WaitForPortAsync(container);
        await RunAsync(container, "(while [ ! -e /sets/enough ]; do sh /sets/scan; sleep 0.1; done > /sets/answers 2>&1) > /dev/null 2>&1 &");

        // ClamAV cannot load these.
        await UpdateAsync(container, "change_version \"$next/daily.cvd\" 90001");
        await WaitForLogAsync(container, RejectedSignatures, "There were no scans for");
        // ClamAV loads these, but they allow the test file.
        await UpdateAsync(
            container,
            "echo '44d88612fea8a8f36de82e1278abb02f:68:allowed' > \"$next/eicar.fp\"; cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, RejectedSignatures, RejectedSignatures, "There were no scans for", "There were no scans for");
        // Not complete, or without our own signatures.
        await UpdateAsync(container, "rm \"$next/main.cvd\"; change_version \"$next/daily.cvd\" 90002");
        await WaitForLogAsync(container, RejectedSignatures, RejectedSignatures, RejectedSignatures);
        await UpdateAsync(container, "rm \"$next/filesentry.ldb\"; change_version \"$next/daily.cvd\" 90003");
        await WaitForLogAsync(container, RejectedSignatures, RejectedSignatures, RejectedSignatures, RejectedSignatures);
        await WaitForPortAsync(container);

        await RunAsync(container, UpdateNow);
        await WaitForLogAsync(container, RememberedSignatures);
        string answers = await RunAsync(container, "touch /sets/enough; sort -u /sets/answers");
        Assert.Contains("stream: Eicar-Small.UNOFFICIAL FOUND", answers, StringComparison.Ordinal);
        Assert.DoesNotContain("OK", answers, StringComparison.Ordinal);

        await container.StopAsync();
        await container.StartAsync();
        await WaitForLogAsync(container, RememberedSignatures, RememberedSignatures);
        await AssertScansAsync(container);
        Assert.Equal(4, Regex.Count(await ReadLogAsync(container), RejectedSignatures));

        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, NewSignatures, "There were no scans for");
        await AssertScansAsync(container);
        Assert.DoesNotContain("update.failed", await RunAsync(container, "ls /var/lib/clamav"), StringComparison.Ordinal);
    }

    // The list comes from the start script of the default deployment. So a rule file that is added there is tested too.
    [Fact]
    public async Task NewSignaturesWithoutOneOfOurRuleFiles_AreNotUsed()
    {
        string[] files = ReadRuleFiles();
        await using IContainer container = CreateContainer(SmallSet + FakeFreshclam);
        await container.StartAsync();
        await WaitForPortAsync(container);
        string checksums = await ReadChecksumsAsync();
        string[] damages = [.. files.Select(file => $"rm \"$next/{file}\""), .. files.Select(file => $"echo >> \"$next/{file}\"")];

        for (int count = 1; count <= damages.Length; count++)
        {
            // The official signatures are good, so only our own ones can be the reason.
            await UpdateAsync(container, $"cp /real/bytecode.cvd \"$next/\"; {damages[count - 1]}");
            string[] expected =
                ["A rule file of FileSentry is missing or changed in /var/lib/clamav/update.next.", RejectedSignatures, "There were no scans for"];
            await WaitForLogAsync(container, [.. Enumerable.Repeat(expected, count).SelectMany(texts => texts)]);
            Assert.Equal(checksums, await ReadChecksumsAsync());
            await RunAsync(container, "rm /var/lib/clamav/update.failed");
        }

        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, NewSignatures);
        await AssertScansAsync(container);
        Assert.Equal(checksums, await ReadChecksumsAsync());

        async Task<string> ReadChecksumsAsync()
        {
            string result = await RunAsync(container, $"cd /var/lib/clamav && sha256sum {string.Join(' ', files)}");
            Assert.Equal(files.Length, result.Split('\n').Length);
            return result;
        }
    }

    // The API watches the free space of the volume, so ClamAV must use exactly this one, also after an update.
    [Fact]
    public async Task TemporaryFiles_AreDeletedAtEveryStart_ButNotWhileAnotherContainerUsesThem()
    {
        const string directory = "/var/lib/clamav-temp";
        const string addLeftovers = $"cd {directory} && mkdir -p 20261228_101112-scantemp.0123456789/part && touch clamav-0123456789abcdef.tmp notes.txt";
        await using IVolume volume = new VolumeBuilder().Build();
        await using IContainer container = CreateContainer(
            $"mkdir -p {directory}; ({addLeftovers})\n" + SmallSet + FakeFreshclam,
            configure: builder => builder.WithVolumeMount(volume, directory));
        // Like "docker compose run clamav clamscan", which can run for hours.
        await using IContainer other = ClamAvContainerFixture.CreateContainer(withSignatures: true, "sleep", "600")
            .WithVolumeMount(volume, directory)
            .Build();
        await container.StartAsync();
        await WaitForPortAsync(container);
        Assert.Equal("notes.txt", await ListAsync());
        Assert.Equal($"TemporaryDirectory {directory}", await RunAsync(container, "grep '^TemporaryDirectory' /tmp/clamd.conf"));

        await RunAsync(container, addLeftovers);
        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, "There were no scans for");
        Assert.Equal("notes.txt", await ListAsync());

        // Every process of the other container holds the lock from its first command on.
        await other.StartAsync();
        await RunAsync(other, "until pgrep -xf 'sleep 600'; do sleep 0.1; done");
        await RunAsync(container, addLeftovers);
        await UpdateAsync(container, "rm \"$next/bytecode.cvd\"");
        await WaitForLogAsync(container, "There were no scans for", "There were no scans for");
        Assert.Equal("20261228_101112-scantemp.0123456789 clamav-0123456789abcdef.tmp notes.txt", await ListAsync());

        // This container still has its own lock, so that the start of another one deletes nothing either.
        await other.StopAsync();
        Assert.Equal("locked", await RunAsync(container, $"flock -n {directory} true || echo locked"));
        await UpdateAsync(container, "rm \"$next/bytecode.cvd\"");
        await WaitForLogAsync(container, "There were no scans for", "There were no scans for", "There were no scans for");
        Assert.Equal("notes.txt", await ListAsync());
        await AssertScansAsync(container);

        Task<string> ListAsync() => RunAsync(container, $"ls {directory} | xargs");
    }

    // ClamAV waits 30 seconds for running scans. This one needs longer, and was harmless so far.
    [Fact]
    public async Task ScanThatIsInterruptedByTheUpdate_IsNeverClean()
    {
        await using IContainer container = CreateContainer(SmallSet + FakeFreshclam);
        await container.StartAsync();
        await WaitForPortAsync(container);
        var content = new Pipe();
        await content.Writer.WriteAsync("harmless"u8.ToArray());
        Task<ClamAvScanResult> scan = CreateClient(container).ScanAsync(content.Reader.AsStream(), default);
        await RunAsync(container, "until pgrep -xf 'nc local:/tmp/clamd.sock'; do sleep 0.1; done");

        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, NewSignatures, "There were no scans for");
        await content.Writer.CompleteAsync();

        ClamAvScanResult result = await scan;
        Assert.True(result.Result == ScanAttemptResult.Failed, result.ToString());
        Assert.True(result.IsRetryable, result.ToString());
        await AssertScansAsync(container);
    }

    [Fact]
    public async Task NoUsableSignaturesAtAll_EndTheContainer()
    {
        await using IContainer container = CreateContainer(SmallSet + FakeFreshclam);
        await container.StartAsync();
        await WaitForPortAsync(container);

        await UpdateAsync(container, "change_version \"$next/daily.cvd\" 90001; echo broken > /var/lib/clamav/main.cvd");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        await container.StartAsync();
        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        string log = await ReadLogAsync(container);
        Assert.Contains("ClamAV ends: the old signatures do not pass the test either.", log, StringComparison.Ordinal);
        Assert.Contains("ClamAV ends: its signatures do not pass the test. The lines above give the reason.", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoppedProcess_EndsTheContainer_OrOnlyTheUpdate()
    {
        await using IContainer container = CreateContainer(SmallSet + FakeFreshclam);
        await container.StartAsync();

        foreach (string process in new[] { "clamd", "nc", "sh -euc" })
        {
            await WaitForPortAsync(container);
            await RunAsync(container, $"pkill -9 -f '^{process} '");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.NotEqual(0, await container.GetExitCodeAsync(timeout.Token));
            await container.StartAsync();
        }

        await WaitForPortAsync(container);
        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"; kill -9 $$");
        await WaitForLogAsync(container, FailedUpdate);
        await AssertScansAsync(container);

        await UpdateAsync(container, "sleep 60");
        DateTimeOffset start = DateTimeOffset.UtcNow;
        await container.StopAsync();
        Assert.InRange(DateTimeOffset.UtcNow - start, TimeSpan.Zero, TimeSpan.FromSeconds(8)); // Docker kills after 10
        Assert.Equal(0, await container.GetExitCodeAsync());
    }

    [Fact]
    public async Task FullDisk_KeepsTheOldSignatures()
    {
        // There is room for the current set, but not for a second one.
        await using IContainer container = CreateContainer(
            SmallSet + FakeFreshclam,
            configure: builder => builder.WithCreateParameterModifier(parameters =>
                parameters.HostConfig!.Tmpfs = new Dictionary<string, string> { ["/var/lib/clamav"] = "size=1000k" }));
        await container.StartAsync();
        await WaitForLogAsync(container, "No space left on device", FailedUpdate);
        await AssertScansAsync(container);

        Assert.Equal(string.Empty, await RunAsync(container, "find /var/lib/clamav -mindepth 1 -type d"));
    }

    // A volume of the default deployment is used as it is, and the default deployment can use it again afterwards.
    [Fact]
    public async Task ExistingSignatures_AreKept_AlsoAfterThisFileIsRemoved()
    {
        await using IVolume volume = new VolumeBuilder().Build();
        await using (IContainer container = CreateContainer(
            SmallSet + FakeFreshclam,
            configure: builder => builder.WithVolumeMount(volume, "/var/lib/clamav")))
        {
            await container.StartAsync();
            await WaitForPortAsync(container);
            await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"; mv \"$next/daily.cvd\" \"$next/daily.cld\"");
            await WaitForLogAsync(container, NewSignatures, "There were no scans for");
        }

        await using IContainer defaultContainer = ClamAvContainerFixture.CreateLowResourceContainer(
            """
            printf '#!/bin/sh\necho "freshclam $*"\n' > /usr/bin/freshclam
            printf '%s' 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE' '!$H+H*' > /malware
            """,
            command: []).WithVolumeMount(volume, "/var/lib/clamav").Build();
        await defaultContainer.StartAsync();
        await WaitForPortAsync(defaultContainer);
        Assert.Contains("FOUND", await RunAsync(defaultContainer, "clamdscan --stream - < /malware"), StringComparison.Ordinal);
        Assert.Contains("daily.cld", await RunAsync(defaultContainer, "ls /var/lib/clamav"), StringComparison.Ordinal);
        // Only the freshclam for later updates runs, not the one that downloads missing signatures before the start.
        Assert.DoesNotContain("freshclam_first", await ReadLogAsync(defaultContainer), StringComparison.Ordinal);
    }

    // After a stop while the new files were put in place, somebody can use the default deployment for some time. Files
    // can also be damaged. In all cases, the good files are the ones in use afterwards.
    [Theory]
    [InlineData("change_version $tested/daily.cvd 19")]
    [InlineData("change_version $tested/daily.cvd unreadable")]
    [InlineData("change_version $tested/main.cvd 19; rm $tested/daily.cvd")]
    [InlineData("rm $tested/main.cvd")]
    [InlineData(": > $tested/main.cvd")]
    [InlineData("rm $tested/*")]
    [InlineData("echo broken > /var/lib/clamav/daily.cvd")]
    [InlineData("change_version /var/lib/clamav/main.cvd unreadable; change_version /var/lib/clamav/daily.cvd 90001")]
    public async Task InterruptedUpdate_DoesNotReplaceNewerSignatures(string damage)
    {
        await using IContainer container = CreateContainer(
            SmallSet
            + $"""
                . /sets/functions
                tested=/var/lib/clamav/update.tested
                mkdir $tested
                cp /real/bytecode.cvd $tested/main.cvd
                cp /real/bytecode.cvd $tested/daily.cvd
                {damage}

            """ + FakeFreshclam);
        await container.StartAsync();
        await AssertScansAsync(container);

        foreach (string file in new[] { "main.cvd", "daily.cvd" })
        {
            Assert.Equal("same", await RunAsync(container, $"cmp /real/bytecode.cvd /var/lib/clamav/{file} && echo same"));
        }

        Assert.DoesNotContain("update.tested", await RunAsync(container, "ls /var/lib/clamav"), StringComparison.Ordinal);
    }

    // An interrupted update also leaves the record of its versions, although they passed their test.
    [Fact]
    public async Task IgnoredInterruptedUpdate_DoesNotCountAsFailed()
    {
        await using IContainer container = CreateContainer(
            SmallSet
            + """
                . /sets/functions
                tested=/var/lib/clamav/update.tested
                mkdir $tested
                cp /real/bytecode.cvd $tested/main.cvd
                cp /real/bytecode.cvd $tested/daily.cvd
                cp /real/bytecode.cvd $tested/bytecode.cvd
                version="$(head -c 100 /real/bytecode.cvd | cut -d : -f 3)"
                printf '%s\n' "main $version" "daily $version" "bytecode $version" > /var/lib/clamav/update.failed
                change_version $tested/daily.cvd unreadable

            """ + FakeFreshclam);
        await container.StartAsync();

        await UpdateAsync(container, "cp /real/bytecode.cvd \"$next/\"");
        await WaitForLogAsync(container, NewSignatures, "There were no scans for");

        Assert.DoesNotContain(RememberedSignatures, await ReadLogAsync(container), StringComparison.Ordinal);
        await AssertScansAsync(container);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("08")]
    [InlineData("51")]
    [InlineData("daily")]
    public async Task InvalidNumberOfChecks_EndsTheContainer(string checks)
    {
        await using IContainer container = CreateContainer(
            SmallSet + FakeFreshclam,
            configure: builder => builder.WithEnvironment("FRESHCLAM_CHECKS", checks));
        await container.StartAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        string log = await ReadLogAsync(container);
        Assert.Contains("ClamAV ends: FRESHCLAM_CHECKS must be a number from 1 to 50.", log, StringComparison.Ordinal);
        Assert.DoesNotContain("up-to-date", log, StringComparison.Ordinal);
    }

    // The servers of ClamAV would block somebody who asks again and again.
    [Fact]
    public async Task FailedPause_LeadsToNoMoreUpdates()
    {
        await using IContainer container = CreateContainer(
            SmallSet + FakeFreshclam,
            configure: builder => builder.WithEnvironment("FRESHCLAM_CHECKS", "50"));
        await container.StartAsync();
        await WaitForPortAsync(container);
        await RunAsync(container, "until pgrep -xf 'sleep 1728'; do sleep 0.1; done; pkill -9 -xf 'sleep 1728'");
        await WaitForLogAsync(container, "The pause failed. ClamAV scans, but gets no new signatures until it is restarted.");
        await Task.Delay(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Regex.Count(await ReadLogAsync(container), "main.cvd database is up-to-date"));
        await AssertScansAsync(container);
    }

    [Fact]
    public async Task FilesWaitDuringTheUpdate_AndRunningScansEndFirst()
    {
        // This ClamAV needs some seconds more for a start, like one with all signatures.
        await using IContainer container = CreateContainer(
            """
            if [ ! -e /sets ]; then
              mv /usr/sbin/clamd /usr/sbin/clamd.real
              printf '#!/bin/sh\nsleep 8\nexec clamd.real "$@"\n' > /usr/sbin/clamd
              chmod 755 /usr/sbin/clamd
            fi

            """ + SmallSet + FakeFreshclam);
        await container.StartAsync();
        await WaitForPortAsync(container);
        var context = new StorageMaintenanceTestContext(factory);
        await context.ResetAsync();
        await using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ClamAV:Port"] = container.GetMappedPublicPort(3310).ToString(CultureInfo.InvariantCulture),
                ["ScannerWorker:Enabled"] = "true",
                ["ScannerWorker:MaximumAttempts"] = "1",
                ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
            })));
        var availability = host.Services.GetRequiredService<ClamAvAvailability>();
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => availability.LastCheck is { IsAvailable: true },
            "the worker checked ClamAV");

        // The last bytes of this file arrive only after ClamAV was asked to stop.
        await UpdateAsync(container, "sh /sets/scan 6 > /sets/answer & sleep 1; cp /real/bytecode.cvd \"$next/\"");
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => IsRefusedAsync(container).GetAwaiter().GetResult(),
            "the port was closed");
        FileRecord clean = await context.InsertWaitingAsync("clean content during an update");
        FileRecord infected = await context.InsertWaitingAsync(
            System.Text.Encoding.ASCII.GetString(IncompleteScanTests.AssembleEicarBytes()));
        await StorageMaintenanceTestContext.WaitUntilAsync(
            () => availability.LastCheck is { IsAvailable: false },
            "the worker noticed the update");
        await WaitForLogAsync(container, NewSignatures);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1)))
        {
            while (await IsWaitingAsync(clean.Id) || await IsWaitingAsync(infected.Id))
            {
                await Task.Delay(100, timeout.Token);
            }
        }

        Assert.Equal("stream: Eicar-Small.UNOFFICIAL FOUND", await RunAsync(container, "cat /sets/answer"));
        Assert.Equal(FileRecordStatus.Clean, (await context.LoadRecordAsync(clean.Id))!.Status);
        Assert.Equal(FileRecordStatus.Infected, (await context.LoadRecordAsync(infected.Id))!.Status);
        Assert.Equal(1, await context.CountScanAttemptsAsync(clean.Id));
        Assert.Equal(1, await context.CountScanAttemptsAsync(infected.Id));

        async Task<bool> IsWaitingAsync(Guid fileId) =>
            (await context.LoadRecordAsync(fileId))!.Status is FileRecordStatus.PendingScan or FileRecordStatus.Scanning;
    }

    // signature-update-steps.sh describes the disturbances. Every one is followed by a normal start.
    [Fact]
    public async Task DisturbanceAtEveryStep_LeavesOneCompleteSet()
    {
        const string prepare =
            """
            mkdir -p /sets/old /sets/new /sets/broken /sets/interrupted
            cp /real/bytecode.cvd /sets/old/main.cvd
            cp /real/bytecode.cvd /sets/old/daily.cvd
            echo '44d88612fea8a8f36de82e1278abb02f:68:Eicar-Small' > /sets/old/eicar.hdb
            echo state > /sets/old/freshclam.dat
            mkdir /sets/old/tmp.0123456789
            cp /real/bytecode.cvd /sets/new/main.cvd
            cp /real/bytecode.cvd /sets/new/daily.cld
            cp /real/bytecode.cvd /sets/new/bytecode.cvd
            cp /real/bytecode.cvd /sets/broken/main.cvd
            { head -c 100 /real/bytecode.cvd | sed 's/:[0-9]*:/:90001:/'; tail -c +101 /real/bytecode.cvd; } > /sets/broken/daily.cvd
            cp -a /sets/old/. /sets/interrupted/
            cp -a /sets/new /sets/interrupted/update.tested
            mkdir /sets/interrupted/update.next
            echo broken > /sets/interrupted/update.next/daily.cvd
            chown -R clamav:clamav /sets
            cp -a /sets/old/. /var/lib/clamav/
            printf '%s' 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE' '!$H+H*' > /sets/malware
            """;
        string script = ClamAvContainerFixture.ReadCommandOfLowResourceProfile()[2];
        string steps = string.Join('\n', ClamAvContainerFixture.ReadRepositoryFile(
            "tests", "FileSentry.IntegrationTests", "signature-update-steps.sh"));

        await Task.WhenAll(
            RunStepsAsync("old", "power-loss"),
            RunStepsAsync("old", "error"),
            RunStepsAsync("broken", "error"),
            RunStepsAsync("interrupted", "power-loss"));

        async Task RunStepsAsync(string first, string disturbance)
        {
            await using IContainer container = ClamAvContainerFixture.CreateLowResourceContainer(
                prepare,
                "sh", "-c", steps, "steps", first, disturbance, script).Build();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            await container.StartAsync(timeout.Token);
            long exitCode = await container.GetExitCodeAsync(timeout.Token);
            string log = await ReadLogAsync(container);
            Assert.True(exitCode == 0, log);
            Match passed = Regex.Match(log, "PASSED: ([0-9]+) steps. After ([0-9]+) of them");
            // Some steps are before the switch, and some after it.
            Assert.InRange(int.Parse(passed.Groups[1].Value, CultureInfo.InvariantCulture), 30, 90);
            int updated = int.Parse(passed.Groups[2].Value, CultureInfo.InvariantCulture);
            Assert.InRange(updated, first == "broken" ? 0 : 10, first == "broken" ? 0 : 90);
        }
    }

    private static IContainer CreateContainer(
        string prepare,
        bool withMirror = false,
        Func<ContainerBuilder, ContainerBuilder>? configure = null)
    {
        ContainerBuilder builder = ClamAvContainerFixture.CreateLowResourceContainer(
            prepare,
            ClamAvContainerFixture.ReadCommandOfLowResourceProfile());
        if (withMirror)
        {
            const UnixFileModes executable = UnixFileModes.UserRead | UnixFileModes.UserExecute
                | UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute;
            string mirror = string.Join('\n', ClamAvContainerFixture.ReadRepositoryFile("scripts", "lib", "signature-mirror.sh"));
            builder = builder
                .WithEnvironment("FRESHCLAM_CONF_PrivateMirror", "http://127.0.0.1:8080")
                .WithResourceMapping(System.Text.Encoding.ASCII.GetBytes(mirror + "\n"), FilePath.Of("/signature-mirror.sh"), fileMode: executable);
        }

        return (configure?.Invoke(builder) ?? builder).Build();
    }

    // The files with our own rules, which the start script of the default deployment writes.
    private static string[] ReadRuleFiles()
    {
        string[] files = Regex.Matches(ClamAvContainerFixture.ReadEntrypointOfDefaultDeployment()[2], "> /var/lib/clamav/(\\S+)")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.True(files.Length >= 5, string.Join(' ', files));
        // The script for updates finds them by this name.
        Assert.All(files, file => Assert.StartsWith("filesentry.", file, StringComparison.Ordinal));
        return files;
    }

    private static ClamAvClient CreateClient(IContainer container) =>
        new(Options.Create(new ClamAvOptions
        {
            Host = "127.0.0.1",
            Port = container.GetMappedPublicPort(3310),
            ScanTimeoutSeconds = 120
        }));

    // Replaces what the next update downloads, and starts it.
    private static async Task UpdateAsync(IContainer container, string download)
    {
        await WaitForPortAsync(container);
        await RunAsync(container, "until pgrep -xf 'sleep 86400'; do sleep 0.1; done");
        await RunAsync(container, $"cat > /sets/download << 'END'\n{download}\nEND\n{UpdateNow}");
    }

    private static async Task AssertScansAsync(IContainer container)
    {
        await WaitForPortAsync(container);
        Assert.Equal("stream: Eicar-Small.UNOFFICIAL FOUND", await RunAsync(container, "sh /sets/scan"));
    }

    private static async Task<bool> IsRefusedAsync(IContainer container) =>
        !(await RunAsync(container, "echo PING | nc 127.0.0.1 3310 || true")).Contains("PONG", StringComparison.Ordinal);

    private static async Task WaitForPortAsync(IContainer container)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (await IsRefusedAsync(container))
        {
            await Task.Delay(200, timeout.Token);
        }
    }

    private static async Task<string> RunAsync(IContainer container, string command) =>
        (await container.ExecAsync(["sh", "-c", command])).Stdout.Trim();

    private static async Task<string> ReadLogAsync(IContainer container)
    {
        (string output, string errors) = await container.GetLogsAsync(timestampsEnabled: false);
        return output + errors;
    }

    // Waits until the log has every text, and as often as it is listed.
    private static async Task WaitForLogAsync(IContainer container, params string[] texts)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(3);
        while (true)
        {
            string log = await ReadLogAsync(container);
            if (texts.GroupBy(text => text).All(group => Regex.Count(log, Regex.Escape(group.Key)) >= group.Count()))
            {
                return;
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, $"The log has not '{string.Join("', '", texts)}':\n{log}");
            await Task.Delay(500);
        }
    }
}
