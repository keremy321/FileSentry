using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Health;

// The checks behind /health/ready. Anyone can call it without a limit, so all callers share one check at a time and its
// result. Only a result that is at most a second old is used again, so a failure and a repair show quickly.
public sealed class SharedReadiness(
    HealthCheckService checks,
    IOptions<HealthCheckServiceOptions> options,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<SharedReadiness> logger) : HealthCheckService
{
    public const string Tag = "ready";

    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(1);

    // Also for a check that ignores its cancellation.
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private Task<HealthReport>? _result;
    private long _completedTimestamp;

    // Used only by the one running check. Each check has its own task, so that the log can name those that hang.
    private (string Name, Task<HealthReport> Result)[] _started = [];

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
            string[] open = [.. _started.Where(check => !check.Result.IsCompleted).Select(check => check.Name)];
            if (open.Length > 0)
            {
                // They still hang after the time limit. Others would only hang as well.
                return NotReady(open);
            }

            using var timeLimit = new CancellationTokenSource(TimeLimit, timeProvider);
            _started =
            [
                .. options.Value.Registrations
                    .Where(registration => registration.Tags.Contains(Tag))
                    .Select(registration => registration.Name)
                    .Select(name => (name, checks.CheckHealthAsync(other => other.Name == name, timeLimit.Token)))
            ];
            try
            {
                await Task.WhenAll(_started.Select(check => check.Result)).WaitAsync(timeLimit.Token);
            }
            catch (Exception)
            {
                // Each check catches its own errors and logs them. So this is the time limit.
            }

            open = [.. _started.Where(check => !check.Result.IsCompletedSuccessfully).Select(check => check.Name)];
            if (open.Length > 0)
            {
                return NotReady(open);
            }

            HealthReport[] reports = [.. _started.Select(check => check.Result.Result)];
            return new HealthReport(
                reports.SelectMany(report => report.Entries).ToDictionary(),
                reports.Min(report => report.Status),
                timeProvider.GetElapsedTime(started));
        }
        finally
        {
            // Read only after this task has ended.
            _completedTimestamp = timeProvider.GetTimestamp();
        }

        HealthReport NotReady(string[] open)
        {
            string names = string.Join(", ", open);
            logger.Log(
                warningFilter.GetLevel($"readiness-{names}", LogLevel.Error, LogLevel.Debug),
                "/health/ready: These checks did not end within {Seconds} seconds: {Checks}.",
                TimeLimit.TotalSeconds,
                names);
            return new HealthReport(
                new Dictionary<string, HealthReportEntry>(),
                HealthStatus.Unhealthy,
                timeProvider.GetElapsedTime(started));
        }
    }
}
