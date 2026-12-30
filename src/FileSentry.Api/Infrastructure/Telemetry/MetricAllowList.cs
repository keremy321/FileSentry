namespace FileSentry.Api.Infrastructure.Telemetry;

internal sealed record AllowedMetric(string Meter, string Name, params string[] Attributes)
{
    // Further series are added up in one series with the attribute "otel.metric.overflow".
    public int SeriesLimit { get; init; } = 50;
}

// The only place that decides which metrics and attributes leave the API. Everything else is dropped.
// docs/metrics.md describes each entry and has the same sections.
internal static class MetricAllowList
{
    public static IReadOnlyList<AllowedMetric> Metrics { get; } =
    [
        // Uploads and storage space
        new(FileSentryMeter.Name, "filesentry.uploads", "filesentry.upload.outcome"),
        new(FileSentryMeter.Name, "filesentry.upload.duration"),
        new(FileSentryMeter.Name, "filesentry.upload.step.duration", "filesentry.upload.step"),
        new(FileSentryMeter.Name, "filesentry.upload.size"),
        new(FileSentryMeter.Name, "filesentry.upload.active"),
        new(FileSentryMeter.Name, "filesentry.storage.free", "filesentry.storage.area"),
        new(FileSentryMeter.Name, "filesentry.storage.reserved", "filesentry.storage.area"),
        new(FileSentryMeter.Name, "filesentry.storage.free.minimum"),
        new(FileSentryMeter.Name, "filesentry.storage.readable", "filesentry.storage.area"),

        // Scanning and workers
        new(FileSentryMeter.Name, "filesentry.scan.attempts", "filesentry.scan.outcome", "error.type"),
        new(FileSentryMeter.Name, "filesentry.scan.retries"),
        new(FileSentryMeter.Name, "filesentry.scan.files", "filesentry.file.status"),
        new(FileSentryMeter.Name, "filesentry.scan.step.duration", "filesentry.scan.step"),
        new(FileSentryMeter.Name, "filesentry.scan.time_to_result"),
        new(FileSentryMeter.Name, "filesentry.promotion.deferrals", "filesentry.promotion.reason"),
        new(FileSentryMeter.Name, "filesentry.scan.space.shortages", "filesentry.scan.shortage"),
        new(FileSentryMeter.Name, "filesentry.scanner.available"),
        new(FileSentryMeter.Name, "filesentry.clamav.self_test"),
        new(FileSentryMeter.Name, "filesentry.worker.stalled", "filesentry.worker"),
        new(FileSentryMeter.Name, "filesentry.worker.progress.age", "filesentry.worker"),

        // Storage maintenance
        new(FileSentryMeter.Name, "filesentry.maintenance.runs",
            "filesentry.maintenance.mode", "filesentry.maintenance.outcome"),
        new(FileSentryMeter.Name, "filesentry.maintenance.duration", "filesentry.maintenance.outcome"),
        new(FileSentryMeter.Name, "filesentry.maintenance.findings", "filesentry.maintenance.finding"),
        new(FileSentryMeter.Name, "filesentry.maintenance.resolved", "filesentry.maintenance.finding"),
        new(FileSentryMeter.Name, "filesentry.maintenance.last_complete"),

        // Backlog, stored bytes, and signatures
        new(FileSentryMeter.Name, "filesentry.files", "filesentry.file.status"),
        new(FileSentryMeter.Name, "filesentry.backlog.files"),
        new(FileSentryMeter.Name, "filesentry.backlog.limit"),
        new(FileSentryMeter.Name, "filesentry.backlog.oldest.age"),
        new(FileSentryMeter.Name, "filesentry.storage.used"),
        new(FileSentryMeter.Name, "filesentry.signatures.age"),
        new(FileSentryMeter.Name, "filesentry.signatures.version"),
        new(FileSentryMeter.Name, "filesentry.sample.age", "filesentry.sample"),

        // Metrics of the platform
        new("Microsoft.AspNetCore.Hosting", "http.server.request.duration",
            "http.request.method", "http.route", "http.response.status_code") { SeriesLimit = 500 },
        new("Microsoft.AspNetCore.Hosting", "http.server.active_requests", "http.request.method"),
        new("Microsoft.AspNetCore.RateLimiting", "aspnetcore.rate_limiting.requests",
            "aspnetcore.rate_limiting.policy", "aspnetcore.rate_limiting.result"),
        new("Microsoft.AspNetCore.Server.Kestrel", "kestrel.active_connections"),
        new("System.Runtime", "dotnet.process.memory.working_set"),
        new("System.Runtime", "dotnet.process.cpu.time", "cpu.mode"),
        new("System.Runtime", "dotnet.gc.collections", "gc.heap.generation"),
        new("System.Runtime", "dotnet.thread_pool.queue.length"),
        new("Npgsql", "db.client.operation.duration"),
        new("Npgsql", "db.client.operation.failed"),
        new("Npgsql", "db.client.connection.count", "db.client.connection.state"),
        new("Npgsql", "db.client.connection.max"),
        new("Npgsql", "db.client.connection.npgsql.timeouts")
    ];
}
