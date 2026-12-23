namespace FileSentry.Client;

/// <summary>Describes the storage quota usage of an owner at one moment.</summary>
/// <param name="UsedBytes">The bytes currently charged to the quota.</param>
/// <param name="LimitBytes">The configured quota in bytes.</param>
/// <param name="AvailableBytes">
/// The remaining bytes. It is zero, never negative, when usage exceeds a lowered quota.
/// </param>
public sealed record StorageUsage(
    long UsedBytes,
    long LimitBytes,
    long AvailableBytes);
