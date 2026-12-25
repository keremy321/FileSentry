namespace FileSentry.Api.Infrastructure.Options;

public sealed class ScanBacklogOptions
{
    public const string SectionName = "ScanBacklog";

    // The only place that sets the default: Compose passes an unset value on as empty.
    public const int DefaultMaximumWaitingFiles = 1000;

    // An upload counts the waiting files twice, and close to the limit three times. Each count reads at
    // most about this many index entries, so its cost stays bounded.
    public const int LargestMaximumWaitingFiles = 100_000;

    // Files of all owners that may wait for a scan, a repeated scan, or a promotion. Empty means
    // the default, and 0 disables the limit.
    public int? MaximumWaitingFiles { get; set; }

    public int WaitingFileLimit => MaximumWaitingFiles ?? DefaultMaximumWaitingFiles;
}
