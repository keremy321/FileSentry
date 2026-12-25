using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Infrastructure.Scanning;

namespace FileSentry.UnitTests;

public sealed class ScanWakeUpTests
{
    private static readonly TimeSpan Polling = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly TimerClock _clock = new();
    private readonly ScanWakeUpSignal _signal;
    private readonly ScanRecoverySchedule _schedule;

    public ScanWakeUpTests()
    {
        _signal = new ScanWakeUpSignal(_clock);
        _schedule = new ScanRecoverySchedule(Polling, _clock);
    }

    [Fact]
    public async Task Signal_EndsTheWaitAtOnce_AndTheTimeoutEndsItWithoutOne()
    {
        Task first = _signal.WaitAsync(Polling, default);
        Assert.False(first.IsCompleted);
        _signal.Set();
        await first.WaitAsync(Limit);
        // .NET disposes the timer directly after it ends the wait.
        Assert.True(SpinWait.SpinUntil(() => _clock.NextTimerIn is null, Limit));

        Task second = _signal.WaitAsync(Polling, default);
        _clock.Advance(Polling - TimeSpan.FromMilliseconds(1));
        Assert.False(second.IsCompleted);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(Limit);
    }

    [Fact]
    public async Task Wait_IsNeverShorterThanItsTimeout()
    {
        Task wait = _signal.WaitAsync(TimeSpan.FromMicroseconds(1200), default);

        Assert.Equal(TimeSpan.FromMilliseconds(2), _clock.NextTimerIn);
        _clock.Advance(TimeSpan.FromMilliseconds(2));
        await wait.WaitAsync(Limit);
        Assert.False(_signal.WaitAsync(TimeSpan.FromTicks(1), default).IsCompleted);
    }

    [Fact]
    public async Task SignalsBeforeTheWait_AreKept_AndAreOneSignal()
    {
        for (int upload = 0; upload < 1000; upload++)
        {
            _signal.Set();
        }

        Assert.True(_signal.WaitAsync(Polling, default).IsCompletedSuccessfully);
        Task next = _signal.WaitAsync(Polling, default);
        Assert.False(next.IsCompleted);
        _signal.Set();
        await next.WaitAsync(Limit);
    }

    [Fact]
    public async Task Upload_DoesNotRunTheWorker()
    {
        int workerThread = 0;
        bool workerContinued = false;
        Task worker = WaitAndStoreThreadAsync();
        var upload = new Thread(() =>
        {
            _signal.Set();
            // The thread is still busy with the request, so nothing else can run on it.
            workerContinued = SpinWait.SpinUntil(() => Volatile.Read(ref workerThread) != 0, Limit);
        });
        upload.Start();
        upload.Join();
        await worker;

        Assert.True(workerContinued);
        Assert.NotEqual(upload.ManagedThreadId, workerThread);

        async Task WaitAndStoreThreadAsync()
        {
            await _signal.WaitAsync(Polling, default).ConfigureAwait(false);
            Volatile.Write(ref workerThread, Environment.CurrentManagedThreadId);
        }
    }

    [Fact]
    public async Task Stop_EndsTheWait()
    {
        using var stopping = new CancellationTokenSource();
        Task wait = _signal.WaitAsync(Polling, stopping.Token);

        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Limit));
        Assert.Null(_clock.NextTimerIn);
    }

    [Fact]
    public void Recovery_RunsAtTheStart_AndThenOncePerInterval()
    {
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);

        _schedule.Completed(recovered: 3, nextDueAtUtc: null);
        Assert.Equal(Polling, _schedule.DueIn);
        _clock.Advance(Polling);
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);
        _schedule.Completed(recovered: 0, _clock.GetUtcNow().AddMinutes(1));
        Assert.Equal(Polling, _schedule.DueIn);
        _schedule.RequestNow();
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);
    }

    [Fact]
    public void Recovery_RunsWhenTheNextWorkIsDue_AndNotBefore()
    {
        DateTimeOffset due = _clock.GetUtcNow().AddMilliseconds(2500.3);
        _schedule.Completed(recovered: 0, due);

        Assert.Equal(due, _clock.GetUtcNow() + _schedule.DueIn);
        _clock.Advance(_schedule.DueIn);
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);
    }

    // The row of such work can be locked, or the batch ended before it.
    [Fact]
    public void WorkThatIsLeft_IsTriedAgainAtOnce_OnlyAfterProgress()
    {
        DateTimeOffset past = _clock.GetUtcNow().AddMinutes(-1);

        _schedule.Completed(recovered: 1, past);
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);
        _schedule.Completed(recovered: 0, past);
        Assert.Equal(TimeSpan.FromSeconds(1), _schedule.DueIn);

        var fast = new ScanRecoverySchedule(TimeSpan.FromMilliseconds(100), _clock);
        fast.Completed(recovered: 0, past);
        Assert.Equal(TimeSpan.FromMilliseconds(100), fast.DueIn);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void ClockThatIsSet_DelaysTheRecoveryByNoMoreThanTheInterval(int days)
    {
        _schedule.Completed(recovered: 0, _clock.GetUtcNow().AddSeconds(5));
        _clock.SetClock(_clock.GetUtcNow().AddDays(days));
        _clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(TimeSpan.Zero, _schedule.DueIn);

        _schedule.Completed(recovered: 0, _clock.GetUtcNow().AddDays(1));
        Assert.Equal(Polling, _schedule.DueIn);
    }
}
