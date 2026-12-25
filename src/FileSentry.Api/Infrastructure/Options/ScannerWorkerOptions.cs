namespace FileSentry.Api.Infrastructure.Options;

public sealed class ScannerWorkerOptions
{
    public const string SectionName = "ScannerWorker";

    public bool Enabled { get; set; } = true;

    public int MaximumAttempts { get; set; } = 3;

    public int InitialRetryDelaySeconds { get; set; } = 5;

    public int MaximumRetryDelaySeconds { get; set; } = 60;

    public int StuckJobTimeoutSeconds { get; set; } = 120;

    // Uploads and planned work wake the worker earlier. This is the longest delay for a file that it
    // was not told about.
    public int PollingIntervalMilliseconds { get; set; } = 10000;
}
