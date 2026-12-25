using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace FileSentry.Api.Application.Storage;

// The storage is not, or may not be, the storage of this installation. The message has no path and no
// ID, because it reaches the log.
public sealed class StorageIdentityException(string message, bool isConfirmed)
    : InvalidOperationException(message)
{
    // False if the identity could not be checked, so a later attempt can succeed without a repair.
    public bool IsConfirmed { get; } = isConfirmed;

    public static StorageIdentityException Create(StorageIdentityResult result, StorageArea area) => result switch
    {
        StorageIdentityResult.Mismatch => new(
            $"The storage area {area} does not belong to this installation: its marker is missing or names another one. Check that the right volume is mounted. Nothing was changed.",
            isConfirmed: true),
        StorageIdentityResult.StoredFilesMissing => new(
            $"The database lists files in the storage area {area}, but none of them was found. Check that the right volume is mounted. Nothing was changed.",
            isConfirmed: true),
        _ => Uncertain($"The storage area {area} could not be checked")
    };

    public static bool IsDatabaseFailure(Exception exception) =>
        exception is DbException or DbUpdateException or TimeoutException
        || exception is InvalidOperationException { InnerException: DbException or TimeoutException };

    public static StorageIdentityException Uncertain(string reason) => new(
        $"{reason}, so it is uncertain whether the storage belongs to this installation. Nothing in storage was accepted. The next start checks again.",
        isConfirmed: false);
}
