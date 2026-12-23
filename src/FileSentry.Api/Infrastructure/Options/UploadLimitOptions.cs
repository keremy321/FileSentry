namespace FileSentry.Api.Infrastructure.Options;

// Bounds how much storage capacity one owner's unfinished uploads can hold, and for how long.
public sealed class UploadLimitOptions
{
    public const string SectionName = "UploadLimits";

    // Uploads one owner (a user or the service identity) may have in progress at once.
    public int MaximumConcurrentPerOwner { get; set; } = 5;

    // Total time to receive one request body, however steadily it arrives. Validation, the
    // database transaction, and the commit are not included.
    public int MaximumReceiveSeconds { get; set; } = 300;
}
