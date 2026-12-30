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

    // True if the scan failed and there was too little space for the temporary files of ClamAV at any time during it, or, if it
    // does not count as an attempt, during the self-test that it needs.
    public bool LackedSpace { get; init; }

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
