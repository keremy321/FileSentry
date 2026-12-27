using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FileSentry.Api.Lite;

// The complete application in the mode Lite. It shares no registration with Full, so nothing of Full, such
// as the database, storage, workers, and users, exists here.
public static class LiteApplication
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        // Nothing uses the proxies yet, but this also refuses the setting of the framework that trusts everyone.
        _ = new TrustedProxyOptions(builder.Configuration);

        builder.Services
            .AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        WebApplication app = builder.Build();

        // The only route without the service key. /health/ready is missing, because Lite cannot scan yet.
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("live")
        });

        app.Logger.LogWarning(
            "The mode Lite is not finished. It cannot scan files yet, and it does not check all settings that both modes have.");
        return app;
    }
}
