namespace FileSentry.Api.Application.Quotas;

// Bytes in storage that no record is charged for, such as leftovers of a crash or of an upload
// whose commit outcome is unknown. Measuring them means listing the storage areas, so the
// result is reused for RefreshInterval; bytes this process knowingly leaves behind are added at
// once instead of waiting for the next measurement.
public sealed class UnchargedStorageEstimate
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _measuring = new(1, 1);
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

    // Measures on first use and when the last result is too old. Only one caller measures;
    // others wait for a first result but keep using an existing one. A failed measurement
    // propagates to its caller and leaves the result outdated, so the next caller tries again.
    public async Task<long> GetAsync(
        Func<CancellationToken, Task<long>> measureAsync,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (IsFresh(timeProvider, out bool hasResult))
        {
            return CurrentBytes;
        }

        TimeSpan maximumWait = hasResult ? TimeSpan.Zero : Timeout.InfiniteTimeSpan;
        if (!await _measuring.WaitAsync(maximumWait, cancellationToken))
        {
            return CurrentBytes;
        }

        try
        {
            if (IsFresh(timeProvider, out _))
            {
                return CurrentBytes;
            }

            lock (_gate)
            {
                _addedSinceMeasurementStarted = 0;
            }

            long measuredBytes = await measureAsync(cancellationToken);
            lock (_gate)
            {
                // Bytes added meanwhile may or may not have been listed; counting them again
                // is the safe choice.
                _bytes = measuredBytes + _addedSinceMeasurementStarted;
                _measuredAtUtc = timeProvider.GetUtcNow();
                return _bytes;
            }
        }
        finally
        {
            _measuring.Release();
        }
    }

    private bool IsFresh(TimeProvider timeProvider, out bool hasResult)
    {
        lock (_gate)
        {
            hasResult = _measuredAtUtc is not null;
            return _measuredAtUtc is DateTimeOffset measuredAtUtc
                && (timeProvider.GetUtcNow() - measuredAtUtc).Duration() < RefreshInterval;
        }
    }
}
