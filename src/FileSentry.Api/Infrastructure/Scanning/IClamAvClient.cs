namespace FileSentry.Api.Infrastructure.Scanning;

public interface IClamAvClient
{
    // False for every answer but the expected one, and if none arrives in time.
    Task<bool> PingAsync(CancellationToken cancellationToken);

    // For the regular check while no file waits. It says nothing about the next file.
    Task<bool> PingWhileIdleAsync(CancellationToken cancellationToken) => PingAsync(cancellationToken);

    Task<ClamAvScanResult> ScanAsync(
        Stream content,
        CancellationToken cancellationToken);
}
