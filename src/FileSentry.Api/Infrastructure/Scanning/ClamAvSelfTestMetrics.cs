using System.Diagnostics.Metrics;
using FileSentry.Api.Infrastructure.Telemetry;

namespace FileSentry.Api.Infrastructure.Scanning;

// docs/metrics.md describes the metric.
public sealed class ClamAvSelfTestMetrics
{
    private readonly ClamAvSelfTest _selfTest;

    public ClamAvSelfTestMetrics(FileSentryMeter meter, ClamAvSelfTest selfTest)
    {
        _selfTest = selfTest;
        _ = meter.Meter.CreateObservableGauge("filesentry.clamav.self_test", Observe, "{state}");
    }

    // No value while ClamAV is not known to be right or wrong, such as while it loads its signatures.
    private IEnumerable<Measurement<int>> Observe() =>
        _selfTest.HasFailed ? [new(0)] : _selfTest.IsShownAsPassed ? [new(1)] : [];
}
