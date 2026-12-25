namespace FileSentry.Api.Infrastructure.Options;

public sealed class ScanBacklogOptions
{
    public const string SectionName = "ScanBacklog";

    // The only place that sets the default: Compose passes an unset value on as empty.
    public const int DefaultMaximumWaitingFiles = 1000;

    // The check reads up to this many index entries twice per upload, so it stays bounded.
    public const int LargestMaximumWaitingFiles = 100_000;

    // Files of all owners that may wait for a scan, a repeated scan, or a promotion. Empty means
    // the default, and 0 disables the limit.
    public int? MaximumWaitingFiles { get; set; }

    public int WaitingFileLimit => MaximumWaitingFiles ?? DefaultMaximumWaitingFiles;
}
