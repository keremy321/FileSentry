namespace FileSentry.Api.Infrastructure.Options;

// Null and empty mean "not set", because Compose passes empty values.
public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";
    public const string EndpointKey = SectionName + ":" + nameof(Endpoint);
    public const string HttpProtobufProtocol = "http/protobuf";
    public const string GrpcProtocol = "grpc";
    public const int DefaultIntervalSeconds = 60;
    public const int MinimumIntervalSeconds = 1;
    public const int MaximumIntervalSeconds = 3600;

    // Base address of the OTLP receiver. Without it, no metrics are exported.
    public string? Endpoint { get; set; }

    public string? Protocol { get; set; }

    // Secret: "name=value" pairs, separated by commas, with percent-encoded special characters.
    public string? Headers { get; set; }

    public int? IntervalSeconds { get; set; }
}
