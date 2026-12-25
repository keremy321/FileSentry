using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class WorkerHealthTests : IDisposable
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly TimerClock _clock = new();
    private readonly ListLogger _logger = new();
    private readonly WorkerHealth _health;
    private readonly WorkerWatchdog _watchdog;

    public WorkerHealthTests()
    {
        _health = CreateHealth(new ClamAvOptions(), new StorageMaintenanceOptions());
        _watchdog = new WorkerWatchdog(_health, new RepeatedWarningFilter(_clock), _clock, _logger);
    }

    public void Dispose() => _watchdog.Dispose();

    // The longest scan plus the fixed allowance, and the longest run plus one step. docs/metrics.md has
    // the numbers of the default settings.
    [Theory]
    [InlineData(5, 30, null, 335, 60)]
    [InlineData(30, 300, 1440, 630, 1470)]
    [InlineData(1, 1, 1, 302, 31)]
    public void LimitsFollowTheConfiguredTimeouts(
        int timeout, int scanTimeout, int? runMinutes, int scannerSeconds, int maintenanceMinutes)
    {
        WorkerHealth health = CreateHealth(
            new ClamAvOptions { TimeoutSeconds = timeout, ScanTimeoutSeconds = scanTimeout },
            new StorageMaintenanceOptions { MaximumRunMinutes = runMinutes });

        Assert.Equal(TimeSpan.FromSeconds(scannerSeconds), health.Scanner.Limit);
        Assert.Equal(TimeSpan.FromMinutes(maintenanceMinutes), health.Maintenance.Limit);
    }

    [Fact]
    public void WorkerWithoutProgress_IsStalledAfterItsLimit_AndNotAnymoreAfterProgress()
    {
        WorkerHeartbeat worker = _health.Scanner;
        worker.Beat();
        _clock.Advance(worker.Limit);
        Assert.Equal(worker.Limit, worker.Age);
        Assert.False(worker.IsStalled);

        _clock.Advance(Second);
        Assert.True(worker.IsStalled);

        worker.Beat();
        Assert.Equal(TimeSpan.Zero, worker.Age);
        Assert.False(worker.IsStalled);
    }

    // The wall clock does not count, because it can be changed.
    [Fact]
    public void PlannedWait_IsProgress_HoweverLongItIs_ButNotAfterItsEnd()
    {
        WorkerHeartbeat worker = _health.Maintenance;
        TimeSpan week = TimeSpan.FromMinutes(StorageMaintenanceOptions.MaximumIntervalMinutes);
        worker.WaitFor(week);
        _clock.SetClock(_clock.GetUtcNow().AddYears(1));
        _clock.Advance(week);
        Assert.Equal(TimeSpan.Zero, worker.Age);

        _clock.Advance(worker.Limit);
        Assert.Equal(worker.Limit, worker.Age);
        Assert.False(worker.IsStalled);
        _clock.Advance(Second);
        Assert.True(worker.IsStalled);
    }

    [Fact]
    public async Task DisabledWorker_IsNeverStalled()
    {
        await _watchdog.StartAsync(default);

        Pass(TimeSpan.FromDays(1));

        Assert.Null(_health.Scanner.Age);
        Assert.False(_health.Scanner.IsStalled);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task StalledWorker_IsLoggedWithinTwoChecks_AndThenEveryTenMinutes()
    {
        await _watchdog.StartAsync(default);
        _health.Scanner.Beat();
        Pass(_health.Scanner.Limit);
        Assert.Empty(_logger.Entries);

        Pass(2 * WorkerWatchdog.CheckInterval);
        (LogLevel level, string message) = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.StartsWith("The background worker scanner has made no progress for ", message);

        Pass(TimeSpan.FromMinutes(30));
        Assert.Equal(4, _logger.Entries.Count(entry => entry.Level == LogLevel.Warning));
        Assert.All(_logger.Entries, entry => Assert.Contains(" scanner ", entry.Message));
    }

    [Fact]
    public async Task EachWorker_HasItsOwnWarning_AndItsEndIsLoggedOnce()
    {
        await _watchdog.StartAsync(default);
        _health.Scanner.Beat();
        _health.Maintenance.Beat();
        Pass(_health.Maintenance.Limit + (2 * WorkerWatchdog.CheckInterval));
        Assert.Single(_logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains(" maintenance ", StringComparison.Ordinal));

        _logger.Entries.Clear();
        _health.Scanner.Beat();
        Pass(3 * WorkerWatchdog.CheckInterval);

        Assert.Single(_logger.Entries, entry => entry
            == (LogLevel.Information, "The background worker scanner makes progress again."));
        Assert.DoesNotContain(_logger.Entries, entry =>
            entry.Level == LogLevel.Information && entry.Message.Contains(" maintenance ", StringComparison.Ordinal));
    }

    // The timer of the watchdog can run before the worker, whose wait ended during the pause.
    [Fact]
    public async Task PauseOfTheWholeProcess_CausesNoWarning()
    {
        await _watchdog.StartAsync(default);

        // The first pause must not count for the second one.
        for (int pause = 1; pause <= 2; pause++)
        {
            _health.Scanner.WaitFor(TimeSpan.FromSeconds(10));
            _clock.Advance(TimeSpan.FromHours(1));
            Assert.True(_health.Scanner.IsStalled);

            _health.Scanner.Beat();
            Pass(WorkerWatchdog.CheckInterval);
        }

        Assert.Empty(_logger.Entries);
    }

    // An exception on a timer thread would end the process.
    [Fact]
    public async Task BrokenLogProvider_DoesNotStopTheWatchdog()
    {
        await _watchdog.StartAsync(default);
        _logger.Fails = true;
        _health.Scanner.Beat();
        Pass(_health.Scanner.Limit + (2 * WorkerWatchdog.CheckInterval));
        _logger.Fails = false;

        Pass(TimeSpan.FromMinutes(11));

        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task StoppedWatchdog_HasNoTimer()
    {
        await _watchdog.StartAsync(default);
        Assert.Equal(WorkerWatchdog.CheckInterval, _clock.NextTimerIn);

        await _watchdog.StopAsync(default);

        Assert.Null(_clock.NextTimerIn);
    }

    // In small steps, so that every timer runs at its time.
    private void Pass(TimeSpan duration)
    {
        for (TimeSpan passed = TimeSpan.Zero; passed < duration; passed += 5 * Second)
        {
            _clock.Advance(5 * Second);
        }
    }

    private WorkerHealth CreateHealth(ClamAvOptions clamAv, StorageMaintenanceOptions maintenance) =>
        new(Options.Create(clamAv), Options.Create(maintenance), _clock);

    private sealed class ListLogger : ILogger<WorkerWatchdog>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public bool Fails { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Fails)
            {
                throw new InvalidOperationException("Simulated log failure.");
            }

            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
