using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Options;

// The messages never repeat a value, because the endpoint and the headers can contain secrets.
public sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    private const string Section = TelemetryOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        var failures = new List<string>();

        if (!string.IsNullOrEmpty(options.Endpoint) && !TryParseEndpoint(options.Endpoint, out _))
        {
            failures.Add(
                $"{Section}:{nameof(options.Endpoint)} must be an absolute http or https URL without a "
                + "user name, password, query, or fragment. Put credentials into "
                + $"{Section}:{nameof(options.Headers)}.");
        }

        if (!string.IsNullOrEmpty(options.Protocol)
            && options.Protocol is not (TelemetryOptions.HttpProtobufProtocol or TelemetryOptions.GrpcProtocol))
        {
            failures.Add(
                $"{Section}:{nameof(options.Protocol)} must be {TelemetryOptions.HttpProtobufProtocol} "
                + $"or {TelemetryOptions.GrpcProtocol}.");
        }

        using (var request = new HttpRequestMessage())
        {
            if (!TryAddHeaders(options.Headers, request.Headers))
            {
                failures.Add(
                    $"{Section}:{nameof(options.Headers)} must contain name=value pairs of valid HTTP "
                    + "request headers, separated by commas. Percent-encode special characters in a value.");
            }
        }

        if (options.IntervalSeconds
            is < TelemetryOptions.MinimumIntervalSeconds or > TelemetryOptions.MaximumIntervalSeconds)
        {
            failures.Add(
                $"{Section}:{nameof(options.IntervalSeconds)} must be between "
                + $"{TelemetryOptions.MinimumIntervalSeconds} and {TelemetryOptions.MaximumIntervalSeconds}.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    internal static bool TryParseEndpoint(string value, [NotNullWhen(true)] out Uri? endpoint) =>
        Uri.TryCreate(value, UriKind.Absolute, out endpoint)
        && (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps)
        && value.IndexOfAny(['@', '?', '#']) < 0;

    internal static bool TryAddHeaders(string? setting, HttpRequestHeaders headers)
    {
        foreach (string pair in (setting ?? string.Empty).Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator < 0)
            {
                return false;
            }

            string name = Uri.UnescapeDataString(pair[..separator].Trim());
            string value = Uri.UnescapeDataString(pair[(separator + 1)..].Trim());

            // Only printable ASCII. A line break would add further headers.
            if (value.AsSpan().ContainsAnyExceptInRange(' ', '~')
                || !headers.TryAddWithoutValidation(name, value))
            {
                return false;
            }
        }

        return true;
    }
}
