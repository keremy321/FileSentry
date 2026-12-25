using System.Globalization;

namespace FileSentry.Api.Infrastructure.Telemetry;

// The connection to the collector. It remembers how the last request ended, because the exporter only
// says that an export failed. Exports run one after the other, on one thread.
internal sealed class CollectorHandler() : DelegatingHandler(new SocketsHttpHandler
{
    // The headers can hold a secret, so they go only to the configured endpoint.
    AllowAutoRedirect = false,
    UseProxy = false,
    UseCookies = false
})
{
    private HttpResponseMessage? _response;
    private Exception? _exception;

    public void Reset()
    {
        _response = null;
        _exception = null;
    }

    // Only fixed names and numbers, never text from the collector or from an exception.
    public string DescribeFailure()
    {
        switch (_exception)
        {
            case HttpRequestException exception:
                return exception.HttpRequestError.ToString();
            case OperationCanceledException:
                return "Timeout";
            case not null:
                return _exception.GetType().Name;
        }

        if (_response is null)
        {
            return "NotSent";
        }

        if (!_response.IsSuccessStatusCode)
        {
            return string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)_response.StatusCode}");
        }

        // gRPC reports errors in a trailer, or in a header if the answer has no body.
        return (_response.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? values)
                || _response.Headers.TryGetValues("grpc-status", out values))
            && int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out int status)
                ? string.Create(CultureInfo.InvariantCulture, $"gRPC {status}")
                : "InvalidResponse";
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return _response = base.Send(request, cancellationToken);
        }
        catch (Exception exception)
        {
            _exception = exception;
            throw;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return _response = await base.SendAsync(request, cancellationToken);
        }
        catch (Exception exception)
        {
            _exception = exception;
            throw;
        }
    }
}
