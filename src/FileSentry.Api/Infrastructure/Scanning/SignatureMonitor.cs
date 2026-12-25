using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Scanning;

// Asks ClamAV for the version of its signatures and logs a warning if they are old. It also runs
// without telemetry, so it is one short command per hour. Nothing else depends on the answer:
// it changes neither scans nor readiness.
public sealed class SignatureMonitor(
    ClamAvClient client,
    IOptions<ClamAvOptions> options,
    IOptions<TelemetryOptions> telemetryOptions,
    TimeProvider timeProvider,
    ILogger<SignatureMonitor> logger) : BackgroundService
{
    // Not during the start of the API, which has more important work.
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);

    // Also the shortest time between two warnings.
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    private long? _unansweredSince;

    public BackgroundSample<ClamAvSignatures> Signatures { get; } =
        new(timeProvider, CheckInterval + TimeSpan.FromMinutes(10));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.SignatureWarningDays == 0 && string.IsNullOrEmpty(telemetryOptions.Value.Endpoint))
        {
            return;
        }

        TimeSpan delay = StartupDelay;
        while (true)
        {
            await Task.Delay(delay, timeProvider, stoppingToken);
            delay = await CheckAsync(stoppingToken);
        }
    }

    // Returns the time until the next check.
    public async Task<TimeSpan> CheckAsync(CancellationToken cancellationToken)
    {
        long timestamp = timeProvider.GetTimestamp();
        string? answer;
        try
        {
            answer = await client.GetVersionAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // An exception that ends a background service would stop the API.
            answer = null;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        ClamAvSignatures? signatures = ClamAvSignatures.Parse(answer, now);
        if (signatures is null)
        {
            Signatures.Fail();
        }
        else
        {
            Signatures.Succeed(signatures, timestamp);
        }

        int warningDays = options.Value.SignatureWarningDays;
        if (answer is null)
        {
            // Not logged at once, because ClamAV can still be starting. The scanner worker reports a
            // ClamAV that is down, but not one that scans and only fails to name its version.
            _unansweredSince ??= timestamp;
            if (warningDays != 0 && timeProvider.GetElapsedTime(_unansweredSince.Value) >= CheckInterval)
            {
                _unansweredSince = timeProvider.GetTimestamp();
                logger.LogWarning(
                    "The age of the virus signatures is unknown, because ClamAV has not named their version for an hour.");
            }

            return RetryInterval;
        }

        _unansweredSince = null;
        if (warningDays == 0)
        {
            return CheckInterval;
        }

        // Only parsed numbers are logged, never the answer itself.
        if (signatures is null)
        {
            logger.LogWarning(
                "The age of the virus signatures is unknown, because ClamAV reports no valid version and date for them.");
        }
        else if (signatures.GetAge(now) > TimeSpan.FromDays(warningDays))
        {
            logger.LogWarning(
                "The virus signatures are {AgeDays} days old (version {SignatureVersion}). ClamAV may miss newer malware. Check why it does not get updates.",
                (int)signatures.GetAge(now).TotalDays,
                signatures.Version);
        }

        return CheckInterval;
    }
}
