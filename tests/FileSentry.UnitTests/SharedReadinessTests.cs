using FileSentry.Api.Infrastructure.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileSentry.UnitTests;

public sealed class SharedReadinessTests
{
    private readonly TimerClock _time = new();
    private readonly ControlledChecks _checks = new();
    private readonly SharedReadiness _readiness;

    public SharedReadinessTests() =>
        _readiness = new SharedReadiness(_checks, _time, NullLogger<SharedReadiness>.Instance);

    [Fact]
    public async Task ParallelCallers_ShareOneCheck_AndItsResultForOneSecond()
    {
        Task<HealthReport>[] callers = [.. Enumerable.Range(0, 200).Select(_ => _readiness.CheckHealthAsync())];
        await _checks.WaitForStartAsync(1);
        // The time counts from the end of the check.
        _time.Advance(TimeSpan.FromSeconds(3));
        _checks.End(HealthStatus.Healthy);

        Assert.All(await Task.WhenAll(callers), report => Assert.Equal(HealthStatus.Healthy, report.Status));
        _time.Advance(SharedReadiness.ResultLifetime - TimeSpan.FromMilliseconds(1));
        Assert.Equal(HealthStatus.Healthy, (await _readiness.CheckHealthAsync()).Status);
        Assert.Equal(1, _checks.Started);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Task<HealthReport> next = _readiness.CheckHealthAsync();
        await _checks.WaitForStartAsync(2);
        _checks.End(HealthStatus.Unhealthy);
        Assert.Equal(HealthStatus.Unhealthy, (await next).Status);
    }

    [Fact]
    public async Task CallerThatGoesAway_DoesNotEndTheCheckOfTheOthers()
    {
        using var gone = new CancellationTokenSource();
        Task<HealthReport> first = _readiness.CheckHealthAsync(gone.Token);
        Task<HealthReport> second = _readiness.CheckHealthAsync();
        await _checks.WaitForStartAsync(1);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        _checks.End(HealthStatus.Healthy);

        Assert.Equal(HealthStatus.Healthy, (await second).Status);
    }

    [Fact]
    public async Task HangingCheck_IsNotReadyAfterTheTimeLimit_AndNoSecondOneStarts()
    {
        Task<HealthReport> caller = _readiness.CheckHealthAsync();
        await _checks.WaitForStartAsync(1);
        _time.Advance(SharedReadiness.TimeLimit);
        Assert.Equal(HealthStatus.Unhealthy, (await caller).Status);

        for (int second = 0; second < 5; second++)
        {
            _time.Advance(SharedReadiness.ResultLifetime);
            Assert.Equal(HealthStatus.Unhealthy, (await _readiness.CheckHealthAsync()).Status);
        }

        Assert.Equal(1, _checks.Started);

        // Too late to count, but now a new check can start.
        _checks.End(HealthStatus.Healthy);
        _time.Advance(SharedReadiness.ResultLifetime);
        Task<HealthReport> next = _readiness.CheckHealthAsync();
        await _checks.WaitForStartAsync(2);
        _checks.End(HealthStatus.Healthy);
        Assert.Equal(HealthStatus.Healthy, (await next).Status);
    }

    // Ignores its cancellation, like a call that hangs in the operating system.
    private sealed class ControlledChecks : HealthCheckService
    {
        private readonly SemaphoreSlim _starts = new(0);
        private TaskCompletionSource<HealthReport> _running = new();
        private int _started;

        public int Started => Volatile.Read(ref _started);

        public async Task WaitForStartAsync(int count)
        {
            Assert.True(await _starts.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(count, Started);
        }

        public void End(HealthStatus status)
        {
            TaskCompletionSource<HealthReport> ended = Interlocked.Exchange(ref _running, new());
            ended.SetResult(new HealthReport(new Dictionary<string, HealthReportEntry>(), status, TimeSpan.Zero));
        }

        public override Task<HealthReport> CheckHealthAsync(
            Func<HealthCheckRegistration, bool>? predicate,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(predicate);
            Task<HealthReport> running = _running.Task;
            Interlocked.Increment(ref _started);
            _starts.Release();
            return running;
        }
    }
}
