namespace FileSentry.Api.Application.Quotas;

// Bytes in storage that no record is charged for, such as leftovers of a crash or of an upload
// whose commit outcome is unknown. Measuring them means listing the storage areas, so the
// result is reused for RefreshInterval; bytes this process knowingly leaves behind are added at
// once instead of waiting for the next measurement.
public sealed class UnchargedStorageEstimate
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private Task _measurement = Task.CompletedTask;
    private long _bytes;
    private long _addedSinceMeasurementStarted;
    private DateTimeOffset? _measuredAtUtc;

    public long CurrentBytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    public void Add(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            _bytes += bytes;
            _addedSinceMeasurementStarted += bytes;
        }
    }

    // Starts a measurement on first use and when the last result is too old, unless one is running. It
    // belongs to no caller: the token ends only the wait. A failed measurement fails for everyone who waits
    // and leaves the result outdated, so the next caller starts a new one.
    //
    // The caller that starts a measurement waits for it, and so does everyone while there is no result.
    // During a later measurement, other callers use the last result. It includes everything that this process
    // left behind since, so only bytes from elsewhere, such as another process, are counted later.
    //
    // A caller must read the reservations before it calls this, and the charged bytes afterwards. An upload that
    // ends during the wait is then counted by its reservation, and one that starts during it sees the
    // reservation of the caller.
    public async Task<long> GetAsync(
        Func<Task<long>> measureAsync,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Task measurement;
        lock (_gate)
        {
            bool isRunning = !_measurement.IsCompleted;
            if (IsFresh(timeProvider) || (isRunning && _measuredAtUtc is not null))
            {
                return _bytes;
            }

            if (!isRunning)
            {
                _addedSinceMeasurementStarted = 0;
                _measurement = Task.Run(() => MeasureAsync(measureAsync, timeProvider), CancellationToken.None);
                // Observes the error, because it is possible that nobody waits anymore.
                _ = _measurement.ContinueWith(
                    static failed => failed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }

            measurement = _measurement;
        }

        await measurement.WaitAsync(cancellationToken);
        return CurrentBytes;
    }

    // Returns when no measurement is running, whatever its result was, or when the token is canceled.
    public async Task WaitForMeasurementAsync(CancellationToken cancellationToken)
    {
        Task measurement;
        lock (_gate)
        {
            measurement = _measurement;
        }

        await measurement.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task MeasureAsync(Func<Task<long>> measureAsync, TimeProvider timeProvider)
    {
        long measuredBytes = await measureAsync();
        lock (_gate)
        {
            // Bytes added meanwhile may or may not have been listed; counting them again
            // is the safe choice.
            _bytes = measuredBytes + _addedSinceMeasurementStarted;
            _measuredAtUtc = timeProvider.GetUtcNow();
        }
    }

    private bool IsFresh(TimeProvider timeProvider) =>
        _measuredAtUtc is DateTimeOffset measuredAtUtc
        && (timeProvider.GetUtcNow() - measuredAtUtc).Duration() < RefreshInterval;
}
