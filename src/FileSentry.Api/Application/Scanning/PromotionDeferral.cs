namespace FileSentry.Api.Application.Scanning;

// Why a clean file waits for its promotion. Only for the metrics; docs/metrics.md defines the values.
public enum PromotionDeferral
{
    // Also a reason that docs/metrics.md does not name yet.
    Other = 0,
    LowSpace = 1,
    NotWritable = 2,
    FlushFailed = 3,
    Unreadable = 4,
    Locked = 5,
    StorageNotVerified = 6
}
