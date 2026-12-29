using System.Diagnostics.Metrics;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.IntegrationTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class ClamAvSelfTestMetricsTests
{
    [Fact]
    public async Task SelfTest_IsOneAfterAPass_ZeroAfterAWrongAnswer_AndMissingOtherwise()
    {
        await using ServiceProvider services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        await using var clamd = new FakeClamd();
        clamd.Start();
        var clock = new TimerClock();
        var selfTest = new ClamAvSelfTest(
            new ClamAvClient(Options.Create(new ClamAvOptions { Port = clamd.Port })),
            clock,
            new RepeatedWarningFilter(clock),
            NullLogger<ClamAvSelfTest>.Instance);
        var meter = new FileSentryMeter(services.GetRequiredService<IMeterFactory>());
        _ = new ClamAvSelfTestMetrics(meter, selfTest);
        Assert.Contains(MetricAllowList.Metrics, metric => metric.Name == "filesentry.clamav.self_test");
        Assert.Empty(Observe());

        await selfTest.GetPassAsync(default);
        Assert.Equal([1], Observe());

        // One test without an answer changes nothing.
        clamd.SelfTestAnswer = _ => null;
        clock.Advance(TimeSpan.FromMinutes(2));
        await selfTest.GetPassAsync(default);
        Assert.Equal([1], Observe());
        clock.Advance(ClamAvSelfTest.RetryDelay);
        await selfTest.GetPassAsync(default);
        Assert.Empty(Observe());

        clamd.SelfTestAnswer = _ => "stream: OK";
        clock.Advance(TimeSpan.FromMinutes(2));
        await selfTest.GetPassAsync(default);
        Assert.Equal([0], Observe());

        // No answer is no proof that ClamAV is right again.
        clamd.SelfTestAnswer = _ => null;
        clock.Advance(TimeSpan.FromMinutes(2));
        await selfTest.GetPassAsync(default);
        Assert.Equal([0], Observe());

        List<int> Observe()
        {
            List<int> values = [];
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, target) =>
                {
                    if (instrument.Meter == meter.Meter)
                    {
                        target.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<int>((_, value, _, _) => values.Add(value));
            listener.Start();
            listener.RecordObservableInstruments();
            return values;
        }
    }
}
