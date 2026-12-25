using System.Reflection;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace FileSentry.Api.Infrastructure.Telemetry;

// Sends the allowed metrics to the collector of the operator. Registered only if an endpoint is set.
// The SDK does the export on its own background thread, so a slow collector cannot delay a request.
internal sealed class MetricExportService(
    IOptions<TelemetryOptions> optionsAccessor,
    RepeatedWarningFilter warningFilter,
    ILogger<MetricExportService> logger) : IHostedService, IDisposable
{
    private const int ExportTimeoutMilliseconds = 10_000;
    private const int ShutdownTimeoutMilliseconds = 2_000;
    private const int MaximumResponseBytes = 64 * 1024;
    private const string MetricsPath = "/v1/metrics";
    private const string RetryVariable = "OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY";

    private readonly Lock _shutdownLock = new();
    private MeterProvider? _provider;
    private HttpClient? _httpClient;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        TelemetryOptions options = optionsAccessor.Value;
        bool grpc = options.Protocol == TelemetryOptions.GrpcProtocol;
        int intervalSeconds = options.IntervalSeconds ?? TelemetryOptions.DefaultIntervalSeconds;

        // An own provider without the configuration of the application. The SDK would otherwise read
        // OTEL_* settings that change what is exported.
        _provider = Sdk.CreateMeterProviderBuilder()
            .ConfigureServices(services =>
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()))
            .SetResourceBuilder(ResourceBuilder.CreateEmpty()
                .AddTelemetrySdk()
                .AddService(
                    "filesentry-api",
                    serviceVersion: Assembly.GetExecutingAssembly().GetName().Version!.ToString(3),
                    autoGenerateServiceInstanceId: false))
            .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
            .AddMeter([.. MetricAllowList.Metrics.Select(metric => metric.Meter).Distinct()])
            .AddView(SelectStream)
            .AddReader(new PeriodicExportingMetricReader(
                CreateExporter(options, grpc),
                intervalSeconds * 1000,
                ExportTimeoutMilliseconds))
            .Build();

        logger.LogInformation(
            "Metrics export is on. (Protocol={Protocol}, IntervalSeconds={IntervalSeconds})",
            grpc ? TelemetryOptions.GrpcProtocol : TelemetryOptions.HttpProtobufProtocol,
            intervalSeconds);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Shutdown();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        // Again, for a failed start. Disposing the provider alone would wait up to 5 seconds.
        Shutdown();
        _provider?.Dispose();
        _httpClient?.Dispose();
    }

    // Sends the last values, but does not wait longer for a collector that does not answer.
    private void Shutdown()
    {
        // Only the first call does something and waits. A test host can stop and dispose at the same
        // time, and disposing must not close the connection before the last export.
        lock (_shutdownLock)
        {
            _provider?.Shutdown(ShutdownTimeoutMilliseconds);
        }
    }

    private static MetricStreamConfiguration SelectStream(System.Diagnostics.Metrics.Instrument instrument)
    {
        AllowedMetric? allowed = MetricAllowList.Metrics.FirstOrDefault(metric =>
            metric.Meter == instrument.Meter.Name && metric.Name == instrument.Name);
        // TagKeys does not filter the attributes of the meter itself, which the SDK sends too.
        return allowed is null || instrument.Meter.Tags?.Any() == true
            ? MetricStreamConfiguration.Drop
            : new MetricStreamConfiguration
            {
                TagKeys = allowed.Attributes,
                CardinalityLimit = allowed.SeriesLimit
            };
    }

    private LoggingMetricExporter CreateExporter(TelemetryOptions options, bool grpc)
    {
        if (!TelemetryOptionsValidator.TryParseEndpoint(options.Endpoint!, out Uri? endpoint))
        {
            throw new InvalidOperationException($"{TelemetryOptions.EndpointKey} is invalid.");
        }

        // The exporter adds the path only for gRPC if the endpoint is set in code.
        if (!grpc && !endpoint.AbsolutePath.EndsWith(MetricsPath, StringComparison.Ordinal))
        {
            endpoint = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + MetricsPath);
        }

        var handler = new CollectorHandler();
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(ExportTimeoutMilliseconds),
            MaxResponseContentBufferSize = MaximumResponseBytes
        };
        // Set here and not in the exporter options, so the SDK never sees the secret.
        TelemetryOptionsValidator.TryAddHeaders(options.Headers, _httpClient.DefaultRequestHeaders);

        // The exporter reads this variable directly, in any letter case. It would keep failed exports
        // in memory or on disk.
        foreach (string name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.Equals(RetryVariable, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        // Every property is set, because the defaults come from OTEL_* environment variables.
        var exporterOptions = new OtlpExporterOptions
        {
            Endpoint = endpoint,
            Protocol = grpc ? OtlpExportProtocol.Grpc : OtlpExportProtocol.HttpProtobuf,
            Headers = null,
            TimeoutMilliseconds = ExportTimeoutMilliseconds,
            Compression = OtlpExportCompression.None,
            MaxResponseSizeBytes = MaximumResponseBytes,
            HttpClientFactory = () => _httpClient
        };
        return new LoggingMetricExporter(exporterOptions, handler, warningFilter, logger);
    }
}
