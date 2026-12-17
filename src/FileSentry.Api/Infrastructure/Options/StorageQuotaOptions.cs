namespace FileSentry.Api.Infrastructure.Options;

public sealed class StorageQuotaOptions
{
    public const string SectionName = "StorageQuota";
    public const long DefaultQuotaBytes = 1024L * 1024 * 1024;

    public long DefaultOwnerQuotaBytes { get; set; } = DefaultQuotaBytes;

    // Keys are owner GUIDs (users or the configured service identity). They are bound as
    // strings because the configuration binder does not bind GUID dictionary keys.
    public Dictionary<string, long> OwnerOverrides { get; set; } = [];
}
