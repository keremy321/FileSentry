using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Infrastructure.Scanning;

public sealed record ClamAvCheck(bool IsAvailable, DateTimeOffset CheckedAtUtc);

// What the scanner worker knows about ClamAV. Only the worker of this process checks and reports;
// anything else can read the last result at any time without a new check.
public sealed class ClamAvAvailability(
    IClamAvClient client,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<ClamAvAvailability> logger)
{
    // A little below the minute that docs/metrics.md promises, because the worker may be late.
    public static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(50);

    // ClamAV itself needs longer than this to load its signatures, so files wait little longer than
    // necessary after it is back. A check is one small connection, and sometimes also the self-test.
    public static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(15);

    // Long enough to store the result of a file and to claim the next one.
    public static readonly TimeSpan RecentAnswerLifetime = TimeSpan.FromMilliseconds(500);

    private volatile ClamAvCheck? _lastCheck;
    private long _lastCheckTimestamp;
    private TimeSpan _checkDelay;
    private int _failedChecks;
    private int _failedConnections;
    private bool _outageWasLogged;
    private bool _hasUnusedAnswer;

    // Null before the first check, and forever if the worker is disabled.
    public ClamAvCheck? LastCheck => _lastCheck;

    // For the metrics, from any thread. Null without a check, or if the last one is older than this. The
    // time is read before the result and written after it, so an old result never looks new.
    public bool? GetRecentResult(TimeSpan maximumAge)
    {
        long timestamp = Volatile.Read(ref _lastCheckTimestamp);
        return _lastCheck is { } check && timeProvider.GetElapsedTime(timestamp) <= maximumAge
            ? check.IsAvailable
            : null;
    }

    // Zero if a check is due. Measured without the wall clock, which can be set back.
    public TimeSpan NextCheckIn
    {
        get
        {
            TimeSpan remaining = _lastCheck is null
                ? TimeSpan.Zero
                : _checkDelay - timeProvider.GetElapsedTime(_lastCheckTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    // Before a file is claimed.
    public async Task<bool> CheckAsync(CancellationToken cancellationToken) =>
        RecordCheck(await client.PingAsync(cancellationToken));

    // The regular check, which needs fewer self-tests.
    public async Task<bool> CheckWhileIdleAsync(CancellationToken cancellationToken) =>
        RecordCheck(await client.PingWhileIdleAsync(cancellationToken));

    private bool RecordCheck(bool isAvailable)
    {
        _failedChecks = isAvailable ? 0 : _failedChecks + 1;
        Record(isAvailable);
        return isAvailable;
    }

    // ClamAV answered the check, but the scan could not reach it. The delays keep growing until a
    // scan gets through, also if the checks in between succeed. Otherwise the same file would be
    // claimed and given back in a fast loop.
    public void ReportConnectionFailed()
    {
        _failedConnections++;
        Record(isAvailable: false);
    }

    public void ReportConnected() => _failedConnections = 0;

    // ClamAV finished a scan with a result and then answered on one more new connection. That says as
    // much as an answered check.
    public void ReportAnswered()
    {
        _failedChecks = 0;
        Record(isAvailable: true);
        _hasUnusedAnswer = true;
    }

    // True once after ReportAnswered, and only for a moment. The next file then needs no check of its own.
    public bool TryUseRecentAnswer()
    {
        bool isRecent = _hasUnusedAnswer
            && timeProvider.GetElapsedTime(_lastCheckTimestamp) < RecentAnswerLifetime;
        _hasUnusedAnswer = false;
        return isRecent;
    }

    private void Record(bool isAvailable)
    {
        _hasUnusedAnswer = false;
        _checkDelay = isAvailable
            ? IdleCheckInterval
            : GetRetryDelay(_failedChecks + _failedConnections);
        _lastCheck = new ClamAvCheck(isAvailable, timeProvider.GetUtcNow());
        Volatile.Write(ref _lastCheckTimestamp, timeProvider.GetTimestamp());

        if (!isAvailable)
        {
            LogLevel level = warningFilter.GetLevel("clamav-unavailable", LogLevel.Warning, LogLevel.Debug);
            logger.Log(level, "ClamAV does not answer, or it did not pass its self-test. Files wait in quarantine until it works again.");
            _outageWasLogged |= level == LogLevel.Warning;
        }
        else if (_outageWasLogged)
        {
            // Only after a logged warning, so it is limited in the same way.
            logger.LogInformation("ClamAV works again. Waiting files are scanned now.");
            _outageWasLogged = false;
        }
    }

    private static TimeSpan GetRetryDelay(int failures)
    {
        TimeSpan delay = TimeSpan.FromSeconds(1L << Math.Min(failures - 1, 10));
        return delay < MaximumRetryDelay ? delay : MaximumRetryDelay;
    }
}
