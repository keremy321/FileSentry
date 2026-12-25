using FileSentry.Api.Infrastructure.Storage;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;

namespace FileSentry.Api.Infrastructure.Telemetry;

// The SDK reports a failed export only to an EventSource, which nobody reads.
internal sealed class LoggingMetricExporter(
    OtlpExporterOptions options,
    CollectorHandler handler,
    RepeatedWarningFilter warningFilter,
    ILogger logger) : OtlpMetricExporter(options)
{
    public override ExportResult Export(in Batch<Metric> metrics)
    {
        handler.Reset();
        ExportResult result = base.Export(metrics);
        if (result != ExportResult.Success)
        {
            logger.Log(
                warningFilter.GetLevel("metrics-export", LogLevel.Warning, LogLevel.Debug),
                "Metrics could not be sent to the collector. Requests are not affected, and the next "
                    + "export tries again. This warning is not repeated for {Minutes} minutes. (Reason={Reason})",
                RepeatedWarningFilter.Interval.TotalMinutes,
                handler.DescribeFailure());
        }

        return result;
    }
}
