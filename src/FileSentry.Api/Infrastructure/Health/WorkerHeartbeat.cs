namespace FileSentry.Api.Infrastructure.Health;

// The time of the last progress of one background worker. A worker reports before each step and before
// each planned wait. Reporting and reading cost one memory access, and nothing here decides about files.
public sealed class WorkerHeartbeat(string name, TimeSpan limit, TimeProvider timeProvider)
{
    private const long NotStarted = long.MinValue;

    // In the future during a planned wait.
    private long _progressTimestamp = NotStarted;

    public string Name { get; } = name;

    // No single step of a healthy worker takes longer.
    public TimeSpan Limit { get; } = limit;

    // Zero during a planned wait, whatever the worker waits for. If it does not continue after the wait,
    // the time counts from the planned end. Null if the worker never started, because it is disabled.
    public TimeSpan? Age
    {
        get
        {
            long progress = Volatile.Read(ref _progressTimestamp);
            if (progress == NotStarted)
            {
                return null;
            }

            TimeSpan age = timeProvider.GetElapsedTime(progress);
            return age > TimeSpan.Zero ? age : TimeSpan.Zero;
        }
    }

    public bool IsStalled => Age > Limit;

    public void Beat() => Volatile.Write(ref _progressTimestamp, timeProvider.GetTimestamp());

    // Call it directly before a wait that ends after this time at the latest.
    public void WaitFor(TimeSpan duration) => Volatile.Write(
        ref _progressTimestamp,
        timeProvider.GetTimestamp() + (long)(duration.TotalSeconds * timeProvider.TimestampFrequency));
}
