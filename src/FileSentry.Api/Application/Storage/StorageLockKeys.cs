using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FileSentry.Api.Application.Storage;

// Domain-separated 64-bit PostgreSQL advisory-lock keys for storage coordination, derived
// like StorageQuotaPolicy.GetOwnerLockKey. A collision can only make maintenance skip an item
// or make an upload wait briefly; it can never allow a deletion.
public static class StorageLockKeys
{
    private static readonly byte[] FileKeyDomain = "FileSentry.FileStorage.v1"u8.ToArray();

    // Held by a maintenance run for its whole duration so only one run is active at a time.
    public static long MaintenanceRunKey { get; } =
        ReadKey(SHA256.HashData("FileSentry.StorageMaintenance.v1"u8));

    // Serializes total-cap decisions across all owners. Only ingestion takes it, always after
    // the owner lock and before the per-file lock, and never while reading a request body.
    public static long TotalCapacityKey { get; } =
        ReadKey(SHA256.HashData("FileSentry.TotalCapacity.v1"u8));

    // Coordinates scan-backlog decisions across all owners. Only ingestion takes it, as its last lock
    // and directly before the commit: shared far below the limit, exclusive close to it.
    public static long ScanBacklogKey { get; } =
        ReadKey(SHA256.HashData("FileSentry.ScanBacklog.v1"u8));

    // Held while the storage identity and its markers are created, so that API processes that start at
    // the same time do this one after the other.
    public static long StorageIdentityKey { get; } =
        ReadKey(SHA256.HashData("FileSentry.StorageIdentity.v1"u8));

    // Shared by every running API process, exclusive for the command --accept-storage.
    public static long StorageUseKey { get; } =
        ReadKey(SHA256.HashData("FileSentry.StorageUse.v1"u8));

    // Ingestion holds this transaction-scoped lock from before a file's bytes enter quarantine
    // until its record commits or rolls back. Maintenance only acts on bytes of a file
    // identifier after acquiring it.
    public static long GetFileKey(Guid fileId)
    {
        Span<byte> input = stackalloc byte[FileKeyDomain.Length + 16];
        FileKeyDomain.CopyTo(input);
        if (!fileId.TryWriteBytes(input[FileKeyDomain.Length..], bigEndian: true, out _))
        {
            throw new InvalidOperationException("The file identifier could not be encoded.");
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, digest);
        return ReadKey(digest);
    }

    private static long ReadKey(ReadOnlySpan<byte> digest) =>
        BinaryPrimitives.ReadInt64BigEndian(digest);
}
