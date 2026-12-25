namespace FileSentry.Api.Domain.Storage;

// The one row that names this installation. Each storage area has the same ID in its marker file.
public sealed class StorageIdentity
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public Guid InstallationId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    // Set once all markers are on disk. Until then a missing marker can be the result of a crash.
    // Afterwards it means that the storage is not the one of this installation. Each acceptance of other
    // storage by the operator sets it again.
    public DateTimeOffset? MarkersCreatedAtUtc { get; set; }
}
