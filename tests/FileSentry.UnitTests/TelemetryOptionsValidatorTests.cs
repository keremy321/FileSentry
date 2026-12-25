using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class TelemetryOptionsValidatorTests
{
    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("", "", "", null)]
    [InlineData("http://collector:4318", "http/protobuf", "Authorization=Bearer%20abc%3D%2C,x-tenant=a=b", 1)]
    [InlineData("https://collector.example/api/v1/otlp/", "grpc", "x-empty=", 3600)]
    public void AcceptsValidSettings(string? endpoint, string? protocol, string? headers, int? interval)
    {
        Assert.True(Validate(endpoint, protocol, headers, interval).Succeeded);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("collector:4318")]
    [InlineData("/v1/metrics")]
    [InlineData("ftp://collector")]
    [InlineData("file:///tmp/metrics")]
    [InlineData("http://")]
    [InlineData("http://secret@collector:4318")]
    [InlineData("http://user:secret@collector:4318")]
    [InlineData("http://collector:4318?token=secret")]
    [InlineData("http://collector:4318/#secret")]
    public void RejectsEndpointWithoutRepeatingIt(string endpoint)
    {
        string message = Assert.Single(Validate(endpoint, null, "x-key=secret", null).Failures!);

        Assert.StartsWith("Telemetry:Endpoint must be", message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("=secret")]
    [InlineData("x key=secret")]
    [InlineData("x-key=secret%0D%0Ax-other: 1")]
    [InlineData("x-key=secret\u00e9")]
    [InlineData("Content-Type=secret")]
    [InlineData("x-first=1,secret")]
    public void RejectsHeadersWithoutRepeatingThem(string headers)
    {
        string message = Assert.Single(Validate("http://collector", null, headers, null).Failures!);

        Assert.StartsWith("Telemetry:Headers must contain", message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http/json", null, "Telemetry:Protocol")]
    [InlineData("GRPC", null, "Telemetry:Protocol")]
    [InlineData(null, 0, "Telemetry:IntervalSeconds")]
    [InlineData(null, 3601, "Telemetry:IntervalSeconds")]
    public void RejectsProtocolAndInterval(string? protocol, int? interval, string expected)
    {
        string message = Assert.Single(Validate("http://collector", protocol, null, interval).Failures!);

        Assert.StartsWith(expected, message, StringComparison.Ordinal);
    }

    [Fact]
    public void DecodesHeaders()
    {
        using var request = new HttpRequestMessage();

        Assert.True(TelemetryOptionsValidator.TryAddHeaders(
            "Authorization = Bearer%20abc%3D%2C , x-tenant=a=b", request.Headers));

        Assert.Equal("Bearer abc=,", Assert.Single(request.Headers.GetValues("Authorization")));
        Assert.Equal("a=b", Assert.Single(request.Headers.GetValues("x-tenant")));
    }

    private static ValidateOptionsResult Validate(
        string? endpoint, string? protocol, string? headers, int? interval) =>
        new TelemetryOptionsValidator().Validate(null, new TelemetryOptions
        {
            Endpoint = endpoint,
            Protocol = protocol,
            Headers = headers,
            IntervalSeconds = interval
        });
}
