using FileSentry.Api.Domain.Scanning;

namespace FileSentry.Api.Infrastructure.Scanning;

// The only scanner of the application. It treats a ClamAV that did not pass its self-test like one that does not
// answer, so files wait. ClamAvClient alone would trust every answer.
public sealed class SelfTestedClamAvClient(ClamAvClient client, ClamAvSelfTest selfTest) : IClamAvClient
{
    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        long requested = selfTest.GetTimestamp();
        if (await CheckClientAsync(cancellationToken))
        {
            if (await selfTest.GetPassAsync(cancellationToken) is not { } pass)
            {
                return false;
            }

            selfTest.ReportAnswered(pass, requested);
            return true;
        }

        return false;
    }

    // The answer does not count as a recent one of the ClamAV that passed, because it can have been restarted in the long
    // time before. So the next file still needs its own test.
    public async Task<bool> PingWhileIdleAsync(CancellationToken cancellationToken)
    {
        if (await CheckClientAsync(cancellationToken))
        {
            return await selfTest.GetPassWhileIdleAsync(cancellationToken) is not null;
        }

        return false;
    }

    public async Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
    {
        if (await selfTest.GetPassAsync(cancellationToken) is not { } pass)
        {
            return ClamAvScanResult.NotReached(ScanFailureCode.ScannerUnavailable);
        }

        long requested = selfTest.GetTimestamp();
        // Reading the file and connecting can take so long that ClamAV was restarted since the test.
        ClamAvScanResult result = await client.ScanAsync(
            content,
            () => selfTest.IsStillCurrent(pass),
            cancellationToken);
        if (result.FailureCode is ScanFailureCode.ScannerUnavailable
            or ScanFailureCode.Timeout
            or ScanFailureCode.MalformedResponse
            or ScanFailureCode.ScannerError)
        {
            selfTest.ReportConnectionLost();
        }
        else if (result.ScannerVersion is not null)
        {
            // Without a version, ClamAV may not have been asked at all, for example if the file could not be read.
            selfTest.ReportAnswered(pass, requested);
        }

        // Detected malware counts in every case.
        if (result.Result != ScanAttemptResult.Clean
            || await selfTest.ConfirmAsync(pass, result.ScannerVersion, cancellationToken))
        {
            return result;
        }

        // A wrong answer in the self-test is not caused by the file. But if ClamAV stopped answering, this file can be
        // the cause, so it counts like a connection that is lost during a scan. Otherwise it could be repeated forever.
        return selfTest.HasFailed
            ? ClamAvScanResult.NotReached(ScanFailureCode.ScannerUnavailable)
            : ClamAvScanResult.Failed(ScanFailureCode.ScannerUnavailable, isRetryable: true);
    }

    private async Task<bool> CheckClientAsync(CancellationToken cancellationToken)
    {
        (bool answers, bool reportsMissingSignatures) = await client.CheckAsync(cancellationToken);
        if (reportsMissingSignatures)
        {
            // No test runs then, so this is the only place that can show it in readiness.
            selfTest.ReportMissingSignatures();
        }
        else if (!answers)
        {
            selfTest.ReportConnectionLost();
        }

        return answers && !reportsMissingSignatures;
    }
}
