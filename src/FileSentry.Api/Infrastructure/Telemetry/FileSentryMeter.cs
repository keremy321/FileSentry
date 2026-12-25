using System.Diagnostics.Metrics;

namespace FileSentry.Api.Infrastructure.Telemetry;

// The meter of all own metrics. Each area creates its instruments in a class of its own, which gets
// this one injected. An instrument is exported only if MetricAllowList names it.
public sealed class FileSentryMeter(IMeterFactory meterFactory)
{
    public const string Name = "FileSentry.Api";

    public Meter Meter { get; } = meterFactory.Create(Name);
}
