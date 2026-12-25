using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.RateLimiting;

namespace FileSentry.Api.Application.Files;

// Counts each upload request that passed authentication exactly once. Only a place around the rate
// limiter and the controller sees every way an upload can end. Used only if metrics are exported.
public sealed class UploadMetricsMiddleware(RequestDelegate next, UploadMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        // The policy that also makes the rate limiter treat a request as an upload.
        if (context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName
            != UploadRateLimitOptions.PolicyName)
        {
            await next(context);
            return;
        }

        var upload = context.RequestServices.GetRequiredService<UploadMeasurement>();
        metrics.Start();
        try
        {
            await next(context);
        }
        catch when (!context.RequestAborted.IsCancellationRequested)
        {
            upload.End(UploadOutcome.FromErrorCode("UPLOAD_FAILED"));
            throw;
        }
        finally
        {
            metrics.Record(upload, context.RequestAborted.IsCancellationRequested);
        }
    }
}
