using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Infrastructure.Scanning;

// Watches the space for the temporary files of ClamAV during one scan. ClamAV can answer "OK" although it could not
// write a part of the content, so its answer counts only if there was enough space all the time.
//
// A full disk between two measurements must not stay hidden, also if everything was deleted again before the second
// one. To fill the disk, something must first write as much as the first measurement found. So the longer the time
// until the next one, the more space the first one must have found. A process that was paused for long therefore
// rejects the answer. This assumes that nothing writes faster than AssumedBytesPerSecond.
public sealed class ScanSpaceWatch : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    // The space that must never be used. It also covers what the measurements do not see exactly.
    public const long MarginBytes = 256L * 1024 * 1024;
    public const long MarginFiles = 5_000;

    // ClamAV itself wrote at most 0.6 GiB and created 160 files per second in our measurements. The rest is for
    // other scans that still run and for other programs.
    public const long AssumedBytesPerSecond = 2L * 1024 * 1024 * 1024;
    public const long AssumedFilesPerSecond = 100_000;

    private readonly Func<TemporarySpace> _read;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly ManualResetEventSlim _ended = new();
    private TemporarySpace _lastSpace;
    private long _lastStarted;
    private bool _hadEnoughSpace = true;

    // Measures once. Start repeats it. Only tests of this class use another clock: how much can be written depends on
    // the real time.
    internal ScanSpaceWatch(Func<TemporarySpace> read, TimeProvider? timeProvider = null)
    {
        _read = read;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastStarted = _timeProvider.GetTimestamp();
        // Nothing was sent to ClamAV before the first measurement, so there is no gap before it.
        _lastSpace = new TemporarySpace(long.MaxValue, long.MaxValue);
        Measure();
    }

    // A thread of its own, because the shared ones can all be busy with uploads.
    internal void Start() =>
        new Thread(() =>
        {
            while (!_ended.Wait(Interval))
            {
                Measure();
            }
        })
        {
            IsBackground = true,
            Name = "Scan space"
        }.Start();

    // Call it after the answer of ClamAV. It measures once more.
    public bool HadEnoughSpace()
    {
        Measure();
        lock (_lock)
        {
            return _hadEnoughSpace;
        }
    }

    public void Dispose() => _ended.Set();

    internal void Measure()
    {
        lock (_lock)
        {
            long started = _timeProvider.GetTimestamp();
            try
            {
                TemporarySpace space = _read();
                // From the start of the last measurement to the end of this one, because it is not known when during
                // a measurement its values were true.
                double gapSeconds = _timeProvider.GetElapsedTime(_lastStarted).TotalSeconds;
                _hadEnoughSpace &= space.AvailableBytes >= MarginBytes
                    && space.AvailableFiles >= MarginFiles
                    && _lastSpace.AvailableBytes >= MarginBytes + (gapSeconds * AssumedBytesPerSecond)
                    && _lastSpace.AvailableFiles >= MarginFiles + (gapSeconds * AssumedFilesPerSecond);
                _lastSpace = space;
                _lastStarted = started;
            }
            catch (Exception)
            {
                // Space that is not known is not enough. An exception would also end the process, because this runs on
                // a thread of its own.
                _hadEnoughSpace = false;
            }
        }
    }
}
