namespace FileSentry.UnitTests;

// A clock that only moves when a test moves it, with timers. Also used by the integration tests.
internal sealed class TimerClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ClockTimer> _timers = [];
    private DateTimeOffset _utcNow = DateTimeOffset.UtcNow;
    private TimeSpan _elapsed;
    private int _startedTimers;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int StartedTimers => Volatile.Read(ref _startedTimers);

    // The time until the next timer ends, or null without one.
    public TimeSpan? NextTimerIn
    {
        get
        {
            lock (_lock)
            {
                return _timers.Count == 0 ? null : _timers.Min(timer => timer.DueAt) - _elapsed;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _elapsed.Ticks;
        }
    }

    // Changes only the wall clock.
    public void SetClock(DateTimeOffset utcNow)
    {
        lock (_lock)
        {
            _utcNow = utcNow;
        }
    }

    public void Advance(TimeSpan duration)
    {
        List<ClockTimer> ended;
        lock (_lock)
        {
            _utcNow += duration;
            _elapsed += duration;
            ended = _timers.FindAll(timer => timer.DueAt <= _elapsed);
            _timers.RemoveAll(ended.Contains);
        }

        ended.ForEach(timer => timer.Run());
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ClockTimer(TimerClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan DueAt { get; private set; }

        public void Run() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    DueAt = clock._elapsed + dueTime;
                    clock._timers.Add(this);
                    Interlocked.Increment(ref clock._startedTimers);
                }
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
