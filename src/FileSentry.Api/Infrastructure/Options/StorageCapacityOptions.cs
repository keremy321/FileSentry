namespace FileSentry.Api.Infrastructure.Options;

public sealed class StorageCapacityOptions
{
    public const string SectionName = "StorageCapacity";
    public const long DefaultMinimumFreeBytes = 1024L * 1024 * 1024;

    // Free space FileSentry leaves on every filesystem it writes to.
    public long MinimumFreeBytes { get; set; } = DefaultMinimumFreeBytes;

    // Limit on all bytes FileSentry stores, across every owner; 0 disables it.
    public long MaximumTotalBytes { get; set; }
}
