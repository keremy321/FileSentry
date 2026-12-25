using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FileSentry.UnitTests;

public sealed class ClamAvAvailabilityTests
{
    private readonly ManualTime _time = new();
    private readonly ScriptedClient _client = new();
    private readonly CollectingLogger _logger = new();
    private readonly ClamAvAvailability _availability;

    public ClamAvAvailabilityTests() => _availability = new ClamAvAvailability(
        _client,
        _time,
        new RepeatedWarningFilter(_time),
        _logger);

    [Fact]
    public async Task FailedChecks_AreRepeatedWithGrowingCappedDelays()
    {
        Assert.Null(_availability.LastCheck);
        Assert.Equal(TimeSpan.Zero, _availability.NextCheckIn);
        _client.IsAvailable = false;
        var delays = new List<double>();
        for (int check = 0; check < 70; check++)
        {
            Assert.False(await _availability.CheckAsync(default));
            delays.Add(_availability.NextCheckIn.TotalSeconds);
        }

        Assert.Equal([1, 2, 4, 8, 15, 15], delays.Take(6));
        Assert.All(delays.Skip(4), delay => Assert.Equal(15, delay));

        _client.IsAvailable = true;
        Assert.True(await _availability.CheckAsync(default));
        Assert.InRange(_availability.NextCheckIn, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
        _client.IsAvailable = false;
        await _availability.CheckAsync(default);
        Assert.Equal(TimeSpan.FromSeconds(1), _availability.NextCheckIn);
    }

    [Fact]
    public async Task LastCheck_KeepsResultAndTime_WithoutANewCheck()
    {
        await _availability.CheckAsync(default);
        DateTimeOffset checkedAt = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(new ClamAvCheck(true, checkedAt), _availability.LastCheck);
        Assert.Equal(ClamAvAvailability.IdleCheckInterval - TimeSpan.FromSeconds(20), _availability.NextCheckIn);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(TimeSpan.Zero, _availability.NextCheckIn);
        Assert.Equal(1, _client.Pings);
    }

    [Fact]
    public async Task FailedConnections_KeepGrowingAcrossSuccessfulChecks_UntilAScanGetsThrough()
    {
        var delays = new List<double>();
        for (int scan = 0; scan < 6; scan++)
        {
            await _availability.CheckAsync(default);
            _availability.ReportConnectionFailed();
            Assert.False(_availability.LastCheck!.IsAvailable);
            delays.Add(_availability.NextCheckIn.TotalSeconds);
        }

        Assert.Equal([1, 2, 4, 8, 15, 15], delays);

        await _availability.CheckAsync(default);
        _availability.ReportConnected();
        _availability.ReportConnectionFailed();
        Assert.Equal(TimeSpan.FromSeconds(1), _availability.NextCheckIn);
    }

    [Fact]
    public async Task AnswerAfterAScan_CountsAsCheck_AndAllowsOneFileForAMoment()
    {
        await _availability.CheckAsync(default);
        Assert.False(_availability.TryUseRecentAnswer());
        _time.Advance(TimeSpan.FromSeconds(40));

        _availability.ReportAnswered();
        Assert.Equal(new ClamAvCheck(true, _time.GetUtcNow()), _availability.LastCheck);
        Assert.Equal(ClamAvAvailability.IdleCheckInterval, _availability.NextCheckIn);
        Assert.True(_availability.TryUseRecentAnswer());
        Assert.False(_availability.TryUseRecentAnswer());

        _availability.ReportAnswered();
        _time.Advance(ClamAvAvailability.RecentAnswerLifetime);
        Assert.False(_availability.TryUseRecentAnswer());

        _availability.ReportAnswered();
        _availability.ReportConnectionFailed();
        Assert.False(_availability.TryUseRecentAnswer());
    }

    [Fact]
    public async Task ClockThatIsSetBack_DoesNotDelayTheNextCheck()
    {
        await _availability.CheckAsync(default);
        _time.SetClock(_time.GetUtcNow().AddDays(-1));
        _time.Advance(ClamAvAvailability.IdleCheckInterval);

        Assert.Equal(TimeSpan.Zero, _availability.NextCheckIn);
    }

    [Fact]
    public async Task Outage_IsLoggedOnceAtTheStartAndTheEnd_AndRepeatedAfterTenMinutes()
    {
        await _availability.CheckAsync(default);
        Assert.Empty(_logger.Visible);

        _client.IsAvailable = false;
        for (int minute = 0; minute <= 10; minute++)
        {
            await _availability.CheckAsync(default);
            Assert.Equal(minute < 10 ? 1 : 2, _logger.Visible.Count);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.All(_logger.Visible, entry => Assert.Equal(LogLevel.Warning, entry));
        _client.IsAvailable = true;
        await _availability.CheckAsync(default);
        await _availability.CheckAsync(default);
        Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Information], _logger.Visible);

        // A connection that comes and goes adds nothing within ten minutes.
        for (int flap = 0; flap < 5; flap++)
        {
            _client.IsAvailable = !_client.IsAvailable;
            await _availability.CheckAsync(default);
        }

        Assert.Equal(3, _logger.Visible.Count);
    }

    private sealed class ScriptedClient : IClamAvClient
    {
        public bool IsAvailable { get; set; } = true;

        public int Pings { get; private set; }

        public Task<bool> PingAsync(CancellationToken cancellationToken)
        {
            Pings++;
            return Task.FromResult(IsAvailable);
        }

        public Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CollectingLogger : ILogger<ClamAvAvailability>
    {
        // Entries at the default level and above.
        public List<LogLevel> Visible { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Information)
            {
                Visible.Add(logLevel);
            }
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _timestamp;

        public void SetClock(DateTimeOffset now) => _now = now;

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            _timestamp += duration.Ticks;
        }
    }
}
