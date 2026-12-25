namespace FileSentry.Api.Infrastructure.Scanning;

// Decides when the scanner worker looks for work that is not a new upload: planned retries, waiting
// promotions, interrupted scans, and infected bytes that could not be removed. That is when the next
// of them is due, but at least once per polling interval, because another process, a restored backup,
// or a changed clock can add work without a notice.
public sealed class ScanRecoverySchedule(TimeSpan pollingInterval, TimeProvider timeProvider)
{
    // Work that is already due but could not be done, for example because its row is locked, must
    // not keep the worker busy.
    private static readonly TimeSpan MinimumRepeatInterval = TimeSpan.FromSeconds(1);

    private long _lastTimestamp;
    private TimeSpan _delay = TimeSpan.Zero;

    public TimeSpan RepeatInterval { get; } =
        pollingInterval < MinimumRepeatInterval ? pollingInterval : MinimumRepeatInterval;

    // Zero if the recovery is due. Measured without the wall clock, which can be set back.
    public TimeSpan DueIn
    {
        get
        {
            TimeSpan remaining = _delay - timeProvider.GetElapsedTime(_lastTimestamp);
            return _delay > TimeSpan.Zero && remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void RequestNow() => _delay = TimeSpan.Zero;

    // Call it after the recovery, with the number of files it changed and the earliest time at which
    // it has work again.
    public void Completed(int recovered, DateTimeOffset? nextDueAtUtc)
    {
        _lastTimestamp = timeProvider.GetTimestamp();
        _delay = pollingInterval;
        if (nextDueAtUtc is not DateTimeOffset due)
        {
            return;
        }

        TimeSpan remaining = due - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            // After some progress there can be more, for example the rest of a full batch.
            remaining = recovered > 0 ? TimeSpan.Zero : RepeatInterval;
        }

        if (remaining < pollingInterval)
        {
            _delay = remaining;
        }
    }
}
