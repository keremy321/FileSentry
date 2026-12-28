using FileSentry.Api.Domain.Scanning;

namespace FileSentry.Api.Infrastructure.Scanning;

public sealed record ClamAvScanResult(
    ScanAttemptResult Result,
    ScanFailureCode? FailureCode = null,
    bool IsRetryable = false,
    string? DetectionName = null,
    string? ScannerVersion = null)
{
    // False only if the file cannot be the cause: the connection failed before any content was sent, or
    // ClamAV has no signatures or fails its self-test.
    public bool CountsAsAttempt { get; init; } = true;

    public static ClamAvScanResult Clean() => new(ScanAttemptResult.Clean);

    public static ClamAvScanResult Infected(string detectionName) => new(
        ScanAttemptResult.Infected,
        DetectionName: detectionName);

    public static ClamAvScanResult Failed(
        ScanFailureCode failureCode,
        bool isRetryable) => new(
            ScanAttemptResult.Failed,
            failureCode,
            isRetryable);

    public static ClamAvScanResult NotReached(ScanFailureCode failureCode) =>
        Failed(failureCode, isRetryable: true) with { CountsAsAttempt = false };
}
