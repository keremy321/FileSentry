using System.Collections.Concurrent;

namespace FileSentry.Api.Infrastructure.Storage;

// A lasting condition, such as a full disk, would repeat its warning for every upload and every
// retry. This lets each condition through at most once per interval; the repeats in between are
// logged at a lower level.
public sealed class RepeatedWarningFilter(TimeProvider timeProvider)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastWarnedAtUtc =
        new(StringComparer.Ordinal);

    public LogLevel GetLevel(string condition, LogLevel level, LogLevel repeatedLevel)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (_lastWarnedAtUtc.TryGetValue(condition, out DateTimeOffset last))
        {
            // Duration() keeps a clock that moved backwards from silencing the warning.
            return (now - last).Duration() >= Interval
                && _lastWarnedAtUtc.TryUpdate(condition, now, last)
                    ? level
                    : repeatedLevel;
        }

        return _lastWarnedAtUtc.TryAdd(condition, now) ? level : repeatedLevel;
    }
}
