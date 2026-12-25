using System.Diagnostics.Metrics;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Telemetry;

// The metrics of the backlog, the stored bytes, and the virus signatures. They only report what the
// background tasks measured last. docs/metrics.md defines the names and values.
public sealed class SampledMetrics
{
    private const string StatusAttribute = "filesentry.file.status";
    private const string SampleAttribute = "filesentry.sample";

    private static readonly FileRecordStatus[] Statuses = Enum.GetValues<FileRecordStatus>();

    public SampledMetrics(
        FileSentryMeter fileSentryMeter,
        DatabaseSampler database,
        SignatureMonitor signatureMonitor,
        IOptions<ScanBacklogOptions> backlogOptions,
        TimeProvider timeProvider)
    {
        Meter meter = fileSentryMeter.Meter;
        BackgroundSample<ClamAvSignatures> signatures = signatureMonitor.Signatures;

        _ = meter.CreateObservableGauge("filesentry.files", ObserveFiles, "{file}");
        _ = meter.CreateObservableGauge(
            "filesentry.backlog.files", () => Observe(database.Backlog.Value?.Files), "{file}");
        _ = meter.CreateObservableGauge(
            "filesentry.backlog.limit",
            () => Observe(backlogOptions.Value.WaitingFileLimit is > 0 and int limit ? limit : (int?)null),
            "{file}");
        _ = meter.CreateObservableGauge(
            "filesentry.backlog.oldest.age", () => Observe(database.Backlog.Value?.OldestAge?.TotalSeconds), "s");
        _ = meter.CreateObservableGauge(
            "filesentry.storage.used", () => Observe(database.Totals.Value?.UsedBytes), "By");
        _ = meter.CreateObservableGauge(
            "filesentry.signatures.age",
            () => Observe(signatures.Value?.GetAge(timeProvider.GetUtcNow()).TotalSeconds),
            "s");
        _ = meter.CreateObservableGauge(
            "filesentry.signatures.version", () => Observe(signatures.Value?.Version), "{version}");
        _ = meter.CreateObservableGauge("filesentry.sample.age", ObserveSampleAges, "s");

        IEnumerable<Measurement<long>> ObserveFiles() => database.Totals.Value is { } totals
            ? Statuses.Select(status => new Measurement<long>(
                totals.Files.GetValueOrDefault(status),
                new KeyValuePair<string, object?>(StatusAttribute, GetName(status))))
            : [];

        Measurement<double>[] ObserveSampleAges() =>
        [
            new(database.Backlog.Age.TotalSeconds, new KeyValuePair<string, object?>(SampleAttribute, "backlog")),
            new(database.Totals.Age.TotalSeconds, new KeyValuePair<string, object?>(SampleAttribute, "totals")),
            new(signatures.Age.TotalSeconds, new KeyValuePair<string, object?>(SampleAttribute, "signatures"))
        ];
    }

    // Missing is not zero, so there is no measurement without a value.
    private static Measurement<T>[] Observe<T>(T? value)
        where T : struct => value is { } known ? [new Measurement<T>(known)] : [];

    // The names are a contract, so renaming an enum member must not change them.
    private static string GetName(FileRecordStatus status) => status switch
    {
        FileRecordStatus.PendingScan => "pending_scan",
        FileRecordStatus.Scanning => "scanning",
        FileRecordStatus.Clean => "clean",
        FileRecordStatus.Infected => "infected",
        FileRecordStatus.ScanFailed => "scan_failed",
        FileRecordStatus.Deleted => "deleted",
        _ => "other"
    };
}
