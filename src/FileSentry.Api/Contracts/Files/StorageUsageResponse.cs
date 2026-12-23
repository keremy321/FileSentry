namespace FileSentry.Api.Contracts.Files;

public sealed record StorageUsageResponse(
    long UsedBytes,
    long LimitBytes,
    long AvailableBytes);
