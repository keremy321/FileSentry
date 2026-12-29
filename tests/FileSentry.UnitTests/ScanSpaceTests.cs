using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

// ClamAV can answer "OK" although it had no space for its temporary files.
public sealed class ScanSpaceTests : IDisposable
{
    private const long Mebibyte = 1024 * 1024;
    private const long Gibibyte = 1024 * Mebibyte;
    private static readonly TemporarySpace Plenty = new(100 * Gibibyte, 10_000_000);

    private readonly TimerClock _clock = new();
    private readonly ListLogger _logger = new();
    private readonly FakeProbe _probe = new() { Space = Plenty };
    private readonly string _root = Directory.CreateTempSubdirectory("filesentry-scan-space-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ------------------------------------------------------------------ one scan

    [Theory]
    [InlineData(ScanSpaceWatch.MarginBytes, ScanSpaceWatch.MarginFiles, true)]
    [InlineData(ScanSpaceWatch.MarginBytes - 1, ScanSpaceWatch.MarginFiles, false)]
    [InlineData(ScanSpaceWatch.MarginBytes, ScanSpaceWatch.MarginFiles - 1, false)]
    [InlineData(0, 0, false)]
    public void SpaceBelowTheMargin_RejectsTheAnswer(long bytes, long files, bool isEnough)
    {
        // Without a gap, only the margin counts.
        _probe.Space = new TemporarySpace(bytes, files);
        using ScanSpaceWatch watch = CreateWatch();

        Assert.Equal(isEnough, watch.HadEnoughSpace());
    }

    [Theory]
    [InlineData(0, 10_000_000)]
    [InlineData(100 * Gibibyte, 0)]
    public void SpaceThatWasTooLowOnce_RejectsTheAnswer_AlsoWhenItIsBack(long bytes, long files)
    {
        using ScanSpaceWatch watch = CreateWatch();
        MeasureAfter(watch, ScanSpaceWatch.Interval);
        _probe.Space = new TemporarySpace(bytes, files);
        MeasureAfter(watch, ScanSpaceWatch.Interval);
        _probe.Space = Plenty;
        MeasureAfter(watch, ScanSpaceWatch.Interval);

        Assert.False(watch.HadEnoughSpace());
    }

    [Theory]
    [InlineData(0, 10_000_000)]
    [InlineData(100 * Gibibyte, 0)]
    public void SpaceAtTheEnd_IsMeasuredAfterTheAnswer(long bytes, long files)
    {
        using ScanSpaceWatch watch = CreateWatch();
        MeasureAfter(watch, ScanSpaceWatch.Interval);
        _probe.Space = new TemporarySpace(bytes, files);

        Assert.False(watch.HadEnoughSpace());
    }

    // The disk gets full and is empty again between two measurements, and both of them find the same space.
    [Theory]
    [InlineData(512, 125, true)]
    [InlineData(512, 126, false)]
    [InlineData(1024, 375, true)]
    [InlineData(1024, 376, false)]
    [InlineData(100 * 1024, 5_000, true)]
    [InlineData(100 * 1024, 60_000, false)]
    public void LongerGap_NeedsMoreSpace(long mebibytes, int gapMilliseconds, bool isEnough)
    {
        _probe.Space = new TemporarySpace(mebibytes * Mebibyte, long.MaxValue);
        using ScanSpaceWatch watch = CreateWatch();
        MeasureAfter(watch, TimeSpan.FromMilliseconds(gapMilliseconds));

        Assert.Equal(isEnough, watch.HadEnoughSpace());
    }

    [Theory]
    [InlineData(20_000, 150, true)]
    [InlineData(20_000, 151, false)]
    public void LongerGap_NeedsMoreFreeFiles(long files, int gapMilliseconds, bool isEnough)
    {
        _probe.Space = new TemporarySpace(long.MaxValue, files);
        using ScanSpaceWatch watch = CreateWatch();
        MeasureAfter(watch, TimeSpan.FromMilliseconds(gapMilliseconds));

        Assert.Equal(isEnough, watch.HadEnoughSpace());
    }

    [Fact]
    public void SpaceThatCameBackAfterALongGap_DoesNotHideTheGap()
    {
        _probe.Space = new TemporarySpace(512 * Mebibyte, long.MaxValue);
        using ScanSpaceWatch watch = CreateWatch();
        _probe.Space = Plenty;
        MeasureAfter(watch, TimeSpan.FromSeconds(1));

        Assert.False(watch.HadEnoughSpace());
    }

    [Fact]
    public void SlowMeasurement_IsPartOfTheGap()
    {
        _probe.Space = new TemporarySpace(512 * Mebibyte, long.MaxValue);
        using ScanSpaceWatch watch = CreateWatch();
        _probe.BeforeRead = () => _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False(watch.HadEnoughSpace());
    }

    // What the first measurement found can already be old when it ends.
    [Theory]
    [InlineData(75, true)]
    [InlineData(76, false)]
    public void GapBeginsWithTheStartOfAMeasurement(int gapMilliseconds, bool isEnough)
    {
        _probe.Space = new TemporarySpace(512 * Mebibyte, long.MaxValue);
        _probe.BeforeRead = () => _clock.Advance(TimeSpan.FromMilliseconds(50));
        using ScanSpaceWatch watch = CreateWatch();
        _probe.BeforeRead = null;
        MeasureAfter(watch, TimeSpan.FromMilliseconds(gapMilliseconds));

        Assert.Equal(isEnough, watch.HadEnoughSpace());
    }

    // Any exception, because one that is not caught would end the process.
    [Theory]
    [InlineData(1, typeof(IOException))]
    [InlineData(2, typeof(IOException))]
    [InlineData(3, typeof(IOException))]
    [InlineData(2, typeof(UnauthorizedAccessException))]
    [InlineData(2, typeof(InvalidOperationException))]
    public void FailedMeasurement_RejectsTheAnswer(int failedRead, Type exception)
    {
        _probe.FailedRead = failedRead;
        _probe.FailureOfRead = (Exception)Activator.CreateInstance(exception)!;
        using ScanSpaceWatch watch = CreateWatch();
        MeasureAfter(watch, ScanSpaceWatch.Interval);

        Assert.False(watch.HadEnoughSpace());
        Assert.Equal(3, _probe.Reads);
    }

    [Fact]
    public async Task StartedWatch_FindsAFullDiskByItself_AndStopsWithTheScan()
    {
        ScanSpaceWatch watch = CreateGuard().Watch();
        _probe.Space = new TemporarySpace(0, 10_000_000);
        await WaitUntilAsync(() => _probe.LowReads > 0);
        _probe.Space = Plenty;

        Assert.False(watch.HadEnoughSpace());
        watch.Dispose();
        await Task.Delay(4 * ScanSpaceWatch.Interval);
        int reads = _probe.Reads;
        await Task.Delay(6 * ScanSpaceWatch.Interval);
        Assert.Equal(reads, _probe.Reads);
    }

    // ------------------------------------------------------------------ the answer of ClamAV

    [Theory]
    [InlineData("OK", true, ScanAttemptResult.Clean)]
    [InlineData("OK", false, ScanAttemptResult.Failed)]
    [InlineData("Some.Name FOUND", true, ScanAttemptResult.Infected)]
    [InlineData("Some.Name FOUND", false, ScanAttemptResult.Infected)]
    [InlineData("Can't write to file ERROR", true, ScanAttemptResult.Failed)]
    [InlineData("Can't write to file ERROR", false, ScanAttemptResult.Failed)]
    public async Task OnlyAnOk_DependsOnTheSpace(string answer, bool hasSpace, ScanAttemptResult expected)
    {
        ClamAvScanResult result = await ScanAsync(answer, () =>
        {
            if (!hasSpace)
            {
                _probe.Space = new TemporarySpace(0, 10_000_000);
            }
        });

        Assert.Equal(expected, result.Result);
        Assert.Equal(expected == ScanAttemptResult.Failed ? ScanFailureCode.ScannerError : null, result.FailureCode);
        Assert.Equal(!hasSpace && expected == ScanAttemptResult.Failed, result.LackedSpace);
        // The file itself can use up the space, so it must not be tried forever.
        Assert.True(result.CountsAsAttempt);
        Assert.True(result.IsRetryable || expected != ScanAttemptResult.Failed);
    }

    [Fact]
    public async Task OkWithoutAMeasurement_IsNotClean()
    {
        ClamAvScanResult result = await ScanAsync("OK", () => _probe.Failure = new IOException("private"));

        Assert.Equal(ScanAttemptResult.Failed, result.Result);
        Assert.True(result.LackedSpace);
    }

    // For example if the disk of ClamAV is already full while it receives the file.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostConnection_StaysWhatItIs_ButReportsTheSpace(bool hasSpace)
    {
        ClamAvScanResult result = await ScanAsync(null, () =>
        {
            if (!hasSpace)
            {
                _probe.Space = new TemporarySpace(0, 10_000_000);
            }
        });

        Assert.Equal(ScanFailureCode.ScannerUnavailable, result.FailureCode);
        Assert.True(result.CountsAsAttempt);
        Assert.Equal(!hasSpace, result.LackedSpace);
    }

    [Fact]
    public async Task ClamAvThatWasNotReached_IsNoShortage()
    {
        _probe.Space = default;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        ClamAvScanResult result = await new ClamAvClient(CreateOptions("", port), CreateGuard(port: port))
            .ScanAsync(new MemoryStream([1]), default);

        Assert.False(result.CountsAsAttempt);
        Assert.False(result.LackedSpace);
    }

    // ------------------------------------------------------------------ before a scan

    [Theory]
    [InlineData(ScanSpaceGuard.MinimumBytesToStart, ScanSpaceGuard.MinimumFilesToStart, true)]
    [InlineData(ScanSpaceGuard.MinimumBytesToStart - 1, ScanSpaceGuard.MinimumFilesToStart, false)]
    [InlineData(ScanSpaceGuard.MinimumBytesToStart, ScanSpaceGuard.MinimumFilesToStart - 1, false)]
    public void Scan_StartsOnlyWithEnoughSpace(long bytes, long files, bool canStart)
    {
        _probe.Space = new TemporarySpace(bytes, files);

        Assert.Equal(canStart, CreateGuard().HasSpaceToStart());
    }

    [Fact]
    public void Scan_DoesNotStart_WithoutAMeasurement()
    {
        _probe.Failure = new UnauthorizedAccessException();

        Assert.False(CreateGuard().HasSpaceToStart());
    }

    // Otherwise uploads would continue while no file could be scanned, or a scan that starts would always fail.
    [Fact]
    public void Limits_FitTogether()
    {
        double neededDuringAScan = ScanSpaceWatch.MarginBytes
            + (ScanSpaceWatch.Interval.TotalSeconds * ScanSpaceWatch.AssumedBytesPerSecond);
        double neededFiles = ScanSpaceWatch.MarginFiles
            + (ScanSpaceWatch.Interval.TotalSeconds * ScanSpaceWatch.AssumedFilesPerSecond);

        Assert.True(neededDuringAScan < ScanSpaceGuard.MinimumBytesToStart);
        Assert.True(neededFiles < ScanSpaceGuard.MinimumFilesToStart);
        Assert.True(ScanSpaceGuard.MinimumBytesToStart < new StorageCapacityOptions().MinimumFreeBytes);
    }

    [Fact]
    public void WaitingFiles_AreLoggedOnceIn10Minutes_AndOnceWhenTheSpaceIsBack()
    {
        ScanSpaceGuard guard = CreateGuard();
        _probe.Space = default;
        for (int look = 0; look < 3; look++)
        {
            Assert.False(guard.HasSpaceToStart());
            guard.WarnThatFilesWait();
        }

        _clock.Advance(RepeatedWarningFilter.Interval);
        guard.WarnThatFilesWait();
        _probe.Space = Plenty;
        Assert.True(guard.HasSpaceToStart());
        Assert.True(guard.HasSpaceToStart());

        Assert.Equal(
            [LogLevel.Warning, LogLevel.Debug, LogLevel.Debug, LogLevel.Warning, LogLevel.Information],
            _logger.Entries.Select(entry => entry.Level));
        Assert.All(_logger.Entries, entry => Assert.DoesNotContain(_root, entry.Message, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ the setting

    [Fact]
    public void WithoutTheSetting_TheQuarantineIsMeasured_AndTheLogSaysSoOnce()
    {
        ScanSpaceGuard guard = CreateGuard();
        guard.CheckAtStartup();
        guard.HasSpaceToStart();

        Assert.Equal(2, _logger.Entries.Count);
        Assert.StartsWith("ClamAV:TemporaryDirectory is not set.", _logger.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains(
            $"measured on the disk of the quarantine. Free are {Plenty.AvailableBytes} bytes and {Plenty.AvailableFiles} files",
            _logger.Entries[1].Message,
            StringComparison.Ordinal);
        Assert.All(_logger.Entries, entry => Assert.DoesNotContain(_probe.LastDirectory!, entry.Message, StringComparison.Ordinal));
        Assert.All(_logger.Entries, entry => Assert.Equal(LogLevel.Information, entry.Level));
        Assert.EndsWith("quarantine", _probe.LastDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void Setting_IsTheMeasuredDirectory_AndTheLogShowsIt()
    {
        ScanSpaceGuard guard = CreateGuard(_root);
        guard.CheckAtStartup();

        Assert.Equal(_root, _probe.LastDirectory);
        (LogLevel level, string message) = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Information, level);
        // An operator can only see here that it is the wrong disk.
        Assert.Contains(
            $"measured in {_root}. Free are {Plenty.AvailableBytes} bytes and {Plenty.AvailableFiles} files",
            message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("file")]
    [InlineData("unreadable")]
    public void UnusableSetting_StopsTheStart(string problem)
    {
        string file = Path.Combine(_root, "file");
        File.WriteAllText(file, "");
        _probe.Failure = problem == "unreadable" ? new IOException() : null;
        ScanSpaceGuard guard = CreateGuard(problem switch
        {
            "missing" => Path.Combine(_root, "missing"),
            "relative" => ".",
            "file" => file,
            _ => _root
        });

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(guard.CheckAtStartup);
        Assert.Contains("ClamAV:TemporaryDirectory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Probe_FailsWithoutTheDirectory()
    {
        var probe = new TemporarySpaceProbe();

        Assert.True(probe.Read(_root).AvailableBytes > 0);
        Assert.Throws<IOException>(() => probe.Read(Path.Combine(_root, "missing")));
    }

    // The structure as Linux returns it, with another number in each field.
    [Theory]
    [InlineData(700, 4096 * 400L, 900)]
    [InlineData(0, 4096 * 400L, long.MaxValue)] // for example Btrfs, which has no limit
    public void Probe_TakesTheRightFields(long files, long expectedBytes, long expectedFiles)
    {
        long[] fields = [512, 4096, 200, 300, 400, files, 800, 900, 1000, 1100, 1200];
        byte[] buffer = new byte[256];
        Buffer.BlockCopy(fields, 0, buffer, 0, fields.Length * sizeof(long));

        Assert.Equal(new TemporarySpace(expectedBytes, expectedFiles), TemporarySpaceProbe.Parse(buffer));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/dev/shm")]
    [InlineData("/proc")] // has no limit for files, and no space
    public async Task Probe_ReadsTheSameAsStat(string? directory)
    {
        directory ??= _root;
        TemporarySpace space = new TemporarySpaceProbe().Read(directory);

        using Process stat = Process.Start(new ProcessStartInfo("stat", ["-f", "-c", "%a %S %c %d", directory])
        {
            RedirectStandardOutput = true
        })!;
        long[] expected = [.. (await stat.StandardOutput.ReadToEndAsync()).Split(' ').Select(long.Parse)];
        await stat.WaitForExitAsync();
        // Other programs use the same disks, so the values are only similar.
        Assert.InRange(space.AvailableBytes - (expected[0] * expected[1]), -Gibibyte / 4, Gibibyte / 4);
        if (expected[2] == 0)
        {
            Assert.Equal(long.MaxValue, space.AvailableFiles);
        }
        else
        {
            Assert.InRange(space.AvailableFiles - expected[3], -20_000, 20_000);
        }
    }

    // ------------------------------------------------------------------ helpers

    private ScanSpaceWatch CreateWatch() => new(() => _probe.Read(_root), _clock);

    private void MeasureAfter(ScanSpaceWatch watch, TimeSpan gap)
    {
        _clock.Advance(gap);
        watch.Measure();
    }

    private ScanSpaceGuard CreateGuard(string temporaryDirectory = "", int port = 3310) => new(
        _probe,
        new StoragePathProvider(Options.Create(new StorageOptions { RootPath = "storage" }), new TestEnvironment(_root)),
        CreateOptions(temporaryDirectory, port),
        new RepeatedWarningFilter(_clock),
        _logger);

    private static IOptions<ClamAvOptions> CreateOptions(string temporaryDirectory, int port) =>
        Options.Create(new ClamAvOptions
        {
            Host = "127.0.0.1",
            Port = port,
            TimeoutSeconds = 5,
            ScanTimeoutSeconds = 30,
            TemporaryDirectory = temporaryDirectory
        });

    // Runs onContent after ClamAV has the complete file and before it answers. Without an answer, it closes the connection.
    private async Task<ClamAvScanResult> ScanAsync(string? answer, Action onContent)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            using (TcpClient scan = await listener.AcceptTcpClientAsync())
            {
                NetworkStream stream = scan.GetStream();
                byte[] request = new byte["zINSTREAM\0".Length + 4 + 1 + 4];
                await stream.ReadExactlyAsync(request);
                onContent();
                if (answer is null)
                {
                    scan.Client.Close(0); // a reset, like after a crash
                    return;
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes($"stream: {answer}\0"));
            }

            // The client asks for the version only after a verdict.
            using TcpClient version = await listener.AcceptTcpClientAsync();
            await version.GetStream().WriteAsync("ClamAV 1.4.7/28000/Mon Dec 28 06:26:25 2026\0"u8.ToArray());
        });
        var client = new ClamAvClient(CreateOptions("", port), CreateGuard(port: port));

        ClamAvScanResult result = await client.ScanAsync(new MemoryStream([1]), default);

        listener.Stop();
        await server.ContinueWith(_ => { }, TaskScheduler.Default);
        return result;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class FakeProbe : ITemporarySpaceProbe
    {
        private readonly Lock _lock = new();
        private TemporarySpace _space;

        public TemporarySpace Space
        {
            get
            {
                lock (_lock)
                {
                    return _space;
                }
            }
            set
            {
                lock (_lock)
                {
                    _space = value;
                }
            }
        }

        public volatile Exception? Failure;

        public int FailedRead { get; set; }

        public Exception FailureOfRead { get; set; } = new IOException();

        public Action? BeforeRead { get; set; }

        public int Reads { get; private set; }

        public int LowReads { get; private set; }

        public string? LastDirectory { get; private set; }

        public TemporarySpace Read(string directoryPath)
        {
            LastDirectory = directoryPath;
            BeforeRead?.Invoke();
            if (++Reads == FailedRead || Failure is not null)
            {
                throw Failure ?? FailureOfRead;
            }

            TemporarySpace space = Space;
            LowReads += space.AvailableBytes == 0 ? 1 : 0;
            return space;
        }
    }

    private sealed class ListLogger : ILogger<ScanSpaceGuard>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class TestEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
