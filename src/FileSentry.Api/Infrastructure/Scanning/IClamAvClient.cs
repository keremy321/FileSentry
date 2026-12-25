namespace FileSentry.Api.Infrastructure.Scanning;

public interface IClamAvClient
{
    // False for every answer but the expected one, and if none arrives in time.
    Task<bool> PingAsync(CancellationToken cancellationToken);

    Task<ClamAvScanResult> ScanAsync(
        Stream content,
        CancellationToken cancellationToken);
}
