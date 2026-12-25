using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Infrastructure.Health;

// Logs a warning if a background worker makes no progress, also without telemetry. It has its own timer,
// because a worker that hangs cannot report itself. It only logs: it restarts nothing and does not
// change readiness.
public sealed class WorkerWatchdog(
    WorkerHealth health,
    RepeatedWarningFilter warningFilter,
    TimeProvider timeProvider,
    ILogger<WorkerWatchdog> logger) : IHostedService, IDisposable
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly Watch[] _watches = [new(health.Scanner), new(health.Maintenance)];
    private ITimer? _timer;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Started separately, because the callback uses the field.
        _timer = timeProvider.CreateTimer(
            _ => Check(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _timer.Change(CheckInterval, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private void Check()
    {
        try
        {
            foreach (Watch watch in _watches)
            {
                Check(watch);
            }
        }
        catch (Exception)
        {
            // Only a log provider can fail here. An exception on a timer thread would end the process.
        }

        // Only now, so that checks never overlap. Does nothing after Dispose.
        _timer!.Change(CheckInterval, Timeout.InfiniteTimeSpan);
    }

    private void Check(Watch watch)
    {
        WorkerHeartbeat heartbeat = watch.Heartbeat;
        if (!heartbeat.IsStalled)
        {
            watch.WasStalled = false;
            if (watch.WasLogged)
            {
                watch.WasLogged = false;
                logger.LogInformation("The background worker {Worker} makes progress again.", heartbeat.Name);
            }

            return;
        }

        if (!watch.WasStalled)
        {
            // After a pause of the whole process, this timer can be faster than the worker. So a warning
            // needs two checks in a row.
            watch.WasStalled = true;
            return;
        }

        LogLevel level = warningFilter.GetLevel(
            $"worker-stalled-{heartbeat.Name}", LogLevel.Warning, LogLevel.Debug);
        logger.Log(
            level,
            "The background worker {Worker} has made no progress for {AgeSeconds} seconds and may hang. Its work waits, and readiness does not show this. If it does not continue, restart the API.",
            heartbeat.Name,
            (long)(heartbeat.Age ?? TimeSpan.Zero).TotalSeconds);
        watch.WasLogged |= level == LogLevel.Warning;
    }

    private sealed class Watch(WorkerHeartbeat heartbeat)
    {
        public WorkerHeartbeat Heartbeat { get; } = heartbeat;

        public bool WasStalled { get; set; }

        public bool WasLogged { get; set; }
    }
}
