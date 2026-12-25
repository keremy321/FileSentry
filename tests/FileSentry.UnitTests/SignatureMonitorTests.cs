using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

// The signature check with the real client and a real TCP connection, and the metrics that report the
// background measurements. The time is Friday, 2026-12-25, 06:26:25.
public sealed class SignatureMonitorTests : IDisposable
{
    private const string SevenDaysOld = "ClamAV 1.4.7/28214/Fri Dec 18 06:26:25 2026";
    private const string OlderThanSevenDays = "ClamAV 1.4.7/28214/Fri Dec 18 06:26:24 2026";
    private const string OneDayOld = "ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2026";
    private const string UnknownAgeWarning =
        "The age of the virus signatures is unknown, because ClamAV reports no valid version and date for them.";

    private readonly ManualTime _time = new();
    private readonly WarningLogger _logger = new();
    private readonly VersionServer _server = new();
    private readonly ClamAvOptions _options = new() { TimeoutSeconds = 1 };
    private readonly TelemetryOptions _telemetry = new();
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly SignatureMonitor _monitor;

    public SignatureMonitorTests()
    {
        _options.Port = _server.Port;
        _monitor = new SignatureMonitor(
            new ClamAvClient(Options.Create(_options)),
            Options.Create(_options),
            Options.Create(_telemetry),
            _time,
            _logger);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        _server.Dispose();
        _services.Dispose();
    }

    [Theory]
    [InlineData(OneDayOld, 7, null)]
    [InlineData(SevenDaysOld, 7, null)]
    [InlineData(OlderThanSevenDays, 7,
        "The virus signatures are 7 days old (version 28214). ClamAV may miss newer malware. Check why it does not get updates.")]
    [InlineData(OlderThanSevenDays, 8, null)]
    [InlineData(OlderThanSevenDays, 0, null)]
    [InlineData("ClamAV 1.4.7", 7, UnknownAgeWarning)]
    [InlineData("ClamAV 1.4.7", 0, null)]
    [InlineData("ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2099", 7, UnknownAgeWarning)]
    public async Task OnlySignaturesOverTheLimitOrOfUnknownAge_AreWarnedAbout(string answer, int limit, string? warning)
    {
        _server.Answer = Encoding.ASCII.GetBytes(answer + "\0");
        _options.SignatureWarningDays = limit;

        Assert.Equal(TimeSpan.FromHours(1), await _monitor.CheckAsync(default));

        Assert.Equal(warning is null ? [] : [warning], _logger.Warnings);
    }

    [Theory]
    [InlineData("endless")]
    [InlineData("silent")]
    [InlineData("closed")]
    [InlineData("control characters")]
    [InlineData("too long")]
    [InlineData("refused")]
    public async Task BrokenAnswer_MakesTheSignaturesUnknown_WithinTheTimeLimit(string behavior)
    {
        await _monitor.CheckAsync(default);
        Assert.Equal(28221, _monitor.Signatures.Value?.Version);
        _time.Advance(TimeSpan.FromMinutes(30));
        switch (behavior)
        {
            case "endless": _server.IsEndless = true; break;
            case "silent": _server.Answer = null; break;
            case "closed": _server.Answer = []; break;
            case "control characters": _server.Answer = "ClamAV 1.4.7/28221/\u001b[2J\0"u8.ToArray(); break;
            case "too long": _server.Answer = Encoding.ASCII.GetBytes("ClamAV " + new string('1', 300) + "\0"); break;
            case "refused": _server.Dispose(); break;
        }

        long start = Stopwatch.GetTimestamp();
        TimeSpan next = await _monitor.CheckAsync(default);

        // The timeout of the client is one second.
        Assert.InRange(Stopwatch.GetElapsedTime(start), TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromMinutes(1), next);
        Assert.Null(_monitor.Signatures.Value);
        Assert.Equal(TimeSpan.FromMinutes(30), _monitor.Signatures.Age);
        Assert.Empty(_logger.Warnings);
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(0, 0)]
    public async Task MissingAnswers_AreWarnedAboutOncePerHour(int limit, int expected)
    {
        _options.SignatureWarningDays = limit;
        _server.Answer = [];
        for (int minute = 0; minute < 60; minute++)
        {
            await _monitor.CheckAsync(default);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Empty(_logger.Warnings);
        for (int minute = 0; minute < 61; minute++)
        {
            await _monitor.CheckAsync(default);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(expected, _logger.Warnings.Count);
        Assert.All(_logger.Warnings, warning => Assert.Equal(
            "The age of the virus signatures is unknown, because ClamAV has not named their version for an hour.",
            warning));

        // An answer starts the hour again.
        _server.Answer = Encoding.ASCII.GetBytes(OneDayOld + "\0");
        await _monitor.CheckAsync(default);
        _server.Answer = [];
        await _monitor.CheckAsync(default);
        _time.Advance(TimeSpan.FromMinutes(59));
        await _monitor.CheckAsync(default);
        Assert.Equal(expected, _logger.Warnings.Count);
    }

    [Fact]
    public async Task UnexpectedException_CountsAsNoAnswer()
    {
        // The client cannot create a timeout from this. Outside of tests, the validation rejects it.
        _options.TimeoutSeconds = -5;

        Assert.Equal(TimeSpan.FromMinutes(1), await _monitor.CheckAsync(default));
        Assert.Null(_monitor.Signatures.Value);
    }

    [Fact]
    public async Task Checks_RunOncePerHour_AndSoonerWhileClamAvDoesNotAnswer()
    {
        _server.Answer = Encoding.ASCII.GetBytes(OlderThanSevenDays + "\0");
        await _monitor.StartAsync(default);

        Assert.Equal(TimeSpan.FromSeconds(10), await _time.NextTimerAsync());
        Assert.Equal(0, _server.Connections);
        for (int hour = 0; hour < 3; hour++)
        {
            _time.RunTimer();
            Assert.Equal(TimeSpan.FromHours(1), await _time.NextTimerAsync());
        }

        Assert.Equal(3, _server.Connections);
        Assert.Equal(3, _logger.Warnings.Count);

        _server.Answer = [];
        _time.RunTimer();
        Assert.Equal(TimeSpan.FromMinutes(1), await _time.NextTimerAsync());
        await _monitor.StopAsync(default);
        Assert.Equal(4, _server.Connections);
    }

    [Theory]
    [InlineData(0, "", false)]
    [InlineData(0, "http://127.0.0.1:4318", true)]
    [InlineData(7, "", true)]
    public async Task WithoutWarningAndTelemetry_ClamAvIsNeverAsked(int limit, string endpoint, bool runs)
    {
        _options.SignatureWarningDays = limit;
        _telemetry.Endpoint = endpoint;

        await _monitor.StartAsync(default);

        if (runs)
        {
            await _time.NextTimerAsync();
        }
        else
        {
            await _monitor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await _monitor.StopAsync(default);
    }

    [Fact]
    public async Task Metrics_ReportOnlyRecentSuccessfulMeasurements()
    {
        // Without a database, every sample fails.
        using ServiceProvider noDatabase = new ServiceCollection().BuildServiceProvider();
        var databaseLogger = new WarningLogger();
        using var database = new DatabaseSampler(
            noDatabase.GetRequiredService<IServiceScopeFactory>(),
            _time,
            new RepeatedWarningFilter(_time),
            databaseLogger);
        var meter = new FileSentryMeter(_services.GetRequiredService<IMeterFactory>());
        var limit = new ScanBacklogOptions();
        _ = new SampledMetrics(meter, database, _monitor, Options.Create(limit), _time);
        string[] missing = ["backlog.limit 1000", "sample.age backlog 60", "sample.age signatures 60", "sample.age totals 60"];

        // Before the first success.
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(missing, Read(meter));

        await _monitor.CheckAsync(default);
        database.Backlog.Succeed(new(3, TimeSpan.FromSeconds(90)), _time.GetTimestamp());
        database.Totals.Succeed(
            new(new Dictionary<FileRecordStatus, long> { [FileRecordStatus.Clean] = 5 }, 1234), _time.GetTimestamp());
        _time.Advance(TimeSpan.FromMinutes(1));
        string[] complete =
        [
            "backlog.files 3", "backlog.limit 1000", "backlog.oldest.age 90", "files clean 5", "files deleted 0",
            "files infected 0", "files pending_scan 0", "files scan_failed 0", "files scanning 0", "sample.age backlog 60",
            "sample.age signatures 60", "sample.age totals 60", "signatures.age 86520", "signatures.version 28221",
            "storage.used 1234"
        ];
        Assert.Equal(complete, Read(meter));

        // A failure removes the values at once, and only the ages remain.
        _server.Answer = [];
        await _monitor.CheckAsync(default);
        await database.SampleAsync(default);
        await database.SampleAsync(default);
        Assert.Equal(missing, Read(meter));
        Assert.Equal(
            ["backlog", "totals"],
            databaseLogger.Warnings.Select(warning => warning.Split(' ')[1]));

        // So does a measurement that never ends.
        database.Backlog.Succeed(new(3, null), _time.GetTimestamp());
        Assert.Contains("backlog.files 3", Read(meter));
        Assert.DoesNotContain(Read(meter), value => value.StartsWith("backlog.oldest.age", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.DoesNotContain("backlog.files 3", Read(meter));

        limit.MaximumWaitingFiles = 0;
        Assert.DoesNotContain(Read(meter), value => value.StartsWith("backlog", StringComparison.Ordinal));
    }

    private static List<string> Read(FileSentryMeter meter)
    {
        var values = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter == meter.Meter)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        listener.RecordObservableInstruments();
        return [.. values.Order(StringComparer.Ordinal)];

        void Add(Instrument instrument, IFormattable value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            values.Add(string.Join(' ', [
                instrument.Name["filesentry.".Length..],
                .. tags.ToArray().Select(tag => (string)tag.Value!),
                value.ToString(null, CultureInfo.InvariantCulture)]));
    }

    // Answers every connection in the same way.
    private sealed class VersionServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _connections;

        public VersionServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public int Connections => Volatile.Read(ref _connections);

        public bool IsEndless { get; set; }

        // Null sends nothing and keeps the connection open.
        public byte[]? Answer { get; set; } = Encoding.ASCII.GetBytes(OneDayOld + "\0");

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] command = new byte["zVERSION\0".Length];
                    await stream.ReadExactlyAsync(command, _stop.Token);
                    Assert.Equal("zVERSION\0", Encoding.ASCII.GetString(command));
                    if (Answer is null)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }

                    do
                    {
                        await stream.WriteAsync(IsEndless ? new byte[1024].Select(_ => (byte)'1').ToArray() : Answer!, _stop.Token);
                    }
                    while (IsEndless);
                }
                catch (Exception exception) when (exception is OperationCanceledException or IOException)
                {
                }
            }
        }
    }

    private sealed class WarningLogger : ILogger<SignatureMonitor>, ILogger<DatabaseSampler>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    // Time stands still, and a timer runs only when a test says so.
    private sealed class ManualTime : TimeProvider
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();
        private DateTimeOffset _now = new(2026, 12, 25, 6, 26, 25, TimeSpan.Zero);
        private long _timestamp;
        private Action? _callback;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            _timestamp += duration.Ticks;
        }

        // Waits until the code under test waits, and returns for how long.
        public async Task<TimeSpan> NextTimerAsync() =>
            await _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public void RunTimer() => _callback!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = () => callback(state);
            _timers.Writer.TryWrite(dueTime);
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
