using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FileSentry.Api.Infrastructure.Health;

// Reports a ClamAV that answers but did not pass its last self-test like one that is down. It only reads the last
// result, because the scanner worker runs the tests.
public sealed class ClamAvSelfTestHealthCheck(ClamAvSelfTest selfTest) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(selfTest.IsMissed
            ? HealthCheckResult.Unhealthy("ClamAV did not pass its self-test.")
            : HealthCheckResult.Healthy());
}
