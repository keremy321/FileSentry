using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Quotas;

// Measures the free space of each storage area in the background, only for the metrics. Uploads never
// use these values: StorageCapacityGuard reads the space itself, under its lock. This class does not
// take that lock, so a disk that does not answer here delays nothing else.
public sealed class StorageSpaceSampler(
    StoragePathProvider storagePaths,
    IStorageSpaceProbe spaceProbe,
    TimeProvider timeProvider) : IHostedService, IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(2);

    private readonly (StorageArea Area, string Path)[] _areas =
    [
        (StorageArea.Temp, storagePaths.TempRootPath),
        (StorageArea.Quarantine, storagePaths.QuarantineRootPath),
        (StorageArea.Clean, storagePaths.CleanRootPath)
    ];

    private readonly long _createdTimestamp = timeProvider.GetTimestamp();
    private readonly Sample?[] _samples = new Sample?[3];
    private ITimer? _timer;

    // Null if there is no recent successful measurement.
    public long? GetFreeBytes(StorageArea area) =>
        Volatile.Read(ref _samples[(int)area]) is Sample sample && IsRecent(sample.Timestamp)
            ? sample.FreeBytes
            : null;

    // Null only until the first measurement. A measurement that does not end counts as unreadable
    // after a while.
    public bool? IsReadable(StorageArea area)
    {
        Sample? sample = Volatile.Read(ref _samples[(int)area]);
        if (!IsRecent(sample?.Timestamp ?? _createdTimestamp))
        {
            return false;
        }

        return sample is null ? null : sample.FreeBytes is not null;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Started separately, because the callback uses the field.
        _timer = timeProvider.CreateTimer(
            _ => Measure(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        return Task.CompletedTask;
    }

    // Does not wait for a measurement that is still running.
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private void Measure()
    {
        foreach ((StorageArea area, string path) in _areas)
        {
            long timestamp = timeProvider.GetTimestamp();
            long? freeBytes;
            try
            {
                freeBytes = spaceProbe.Read(path).AvailableBytes;
            }
            catch (Exception)
            {
                // Not logged here. The guard logs it when an upload or a promotion needs the space.
                freeBytes = null;
            }

            Volatile.Write(ref _samples[(int)area], new Sample(freeBytes, timestamp));
        }

        // Only now, so that measurements never overlap. Does nothing after Dispose.
        _timer!.Change(Interval, Timeout.InfiniteTimeSpan);
    }

    private bool IsRecent(long timestamp) => timeProvider.GetElapsedTime(timestamp) <= MaximumAge;

    private sealed record Sample(long? FreeBytes, long Timestamp);
}
