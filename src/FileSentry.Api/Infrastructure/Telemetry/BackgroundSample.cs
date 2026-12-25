namespace FileSentry.Api.Infrastructure.Telemetry;

// The result of the last background measurement. One task writes it, and metrics read it at any time
// without waiting. A value disappears if a later measurement failed or if it is too old, so it is never
// taken for a new one.
public sealed class BackgroundSample<T>(TimeProvider timeProvider, TimeSpan maximumAge)
    where T : class
{
    private volatile State _state = new(null, timeProvider.GetTimestamp());

    public T? Value
    {
        get
        {
            State state = _state;
            return timeProvider.GetElapsedTime(state.SucceededAt) <= maximumAge ? state.Value : null;
        }
    }

    // The time since the last success, or since the start before the first one.
    public TimeSpan Age => timeProvider.GetElapsedTime(_state.SucceededAt);

    // The timestamp is from the start of the measurement.
    public void Succeed(T value, long timestamp) => _state = new State(value, timestamp);

    public void Fail() => _state = _state with { Value = null };

    private sealed record State(T? Value, long SucceededAt);
}
