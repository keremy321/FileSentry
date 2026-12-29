using FileSentry.Api.Domain.Scanning;

namespace FileSentry.Api.Infrastructure.Scanning;

// The only scanner of the application. It treats a ClamAV that did not pass its self-test like one that does not
// answer, so files wait. ClamAvClient alone would trust every answer.
public sealed class SelfTestedClamAvClient(ClamAvClient client, ClamAvSelfTest selfTest) : IClamAvClient
{
    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        long requested = selfTest.GetTimestamp();
        if (await client.PingAsync(cancellationToken))
        {
            if (await selfTest.GetPassAsync(cancellationToken) is not { } pass)
            {
                return false;
            }

            selfTest.ReportAnswered(pass, requested);
            return true;
        }

        selfTest.ReportConnectionLost();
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
            // Without a version, the connection after the scan was lost. The scan is complete, so this file is not affected.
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
}
