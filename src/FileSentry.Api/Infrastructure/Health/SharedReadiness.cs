using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FileSentry.Api.Infrastructure.Health;

// The checks behind /health/ready. Anyone can call it without a limit, so all callers share one check at a time and its
// result. Only a result that is at most a second old is used again, so a failure and a repair show quickly.
public sealed class SharedReadiness(
    HealthCheckService checks,
    TimeProvider timeProvider,
    ILogger<SharedReadiness> logger) : HealthCheckService
{
    public const string Tag = "ready";

    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(1);

    // Also for a check that ignores its cancellation.
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private Task<HealthReport>? _result;
    private long _completedTimestamp;

    // Used only by the one running check.
    private Task<HealthReport>? _started;

    // A caller that goes away only stops its own waiting. The checks are always those with the tag, because the result
    // is for every caller.
    public override Task<HealthReport> CheckHealthAsync(
        Func<HealthCheckRegistration, bool>? predicate,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_result is null
                || (_result.IsCompleted && timeProvider.GetElapsedTime(_completedTimestamp) >= ResultLifetime))
            {
                _result = Task.Run(RunAsync, CancellationToken.None);
            }

            return _result.WaitAsync(cancellationToken);
        }
    }

    private async Task<HealthReport> RunAsync()
    {
        long started = timeProvider.GetTimestamp();
        try
        {
            if (_started is { IsCompleted: false })
            {
                // It still hangs after its time limit. Another one would only hang as well.
                return NotReady();
            }

            using var timeLimit = new CancellationTokenSource(TimeLimit, timeProvider);
            _started = checks.CheckHealthAsync(registration => registration.Tags.Contains(Tag), timeLimit.Token);
            return await _started.WaitAsync(timeLimit.Token);
        }
        catch (Exception)
        {
            // Each check catches its own errors and logs them. So this is the time limit.
            return NotReady();
        }
        finally
        {
            // Read only after this task has ended.
            _completedTimestamp = timeProvider.GetTimestamp();
        }

        HealthReport NotReady()
        {
            logger.LogError(
                "The checks for /health/ready did not end within {Seconds} seconds. PostgreSQL or ClamAV hangs.",
                TimeLimit.TotalSeconds);
            return new HealthReport(
                new Dictionary<string, HealthReportEntry>(),
                HealthStatus.Unhealthy,
                timeProvider.GetElapsedTime(started));
        }
    }
}
