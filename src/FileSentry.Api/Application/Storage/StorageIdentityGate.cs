using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// Whether storage is the storage of this installation right now. Every operation on stored files asks
// directly before it uses storage, and stops if the answer is no.
//
// Each call reads the three small markers, so there is no old result, and work continues by itself once
// the right storage is back. The ID comes from the start and does not change while the API runs. A volume
// that is replaced between the answer and the use of a file is only noticed by the next call. A file
// that is already open belongs to the storage that was checked.
public sealed class StorageIdentityGate(StoragePathProvider storagePaths, ILogger<StorageIdentityGate> logger)
{
    public const string ErrorCode = "STORAGE_NOT_VERIFIED";
    public const string ErrorTitle = "Storage is not available";
    public const string ErrorDetail = "The file storage could not be verified. Try again later.";
    public const int RetryAfterSeconds = 60;

    private readonly Lock _lock = new();
    private Guid? _installationId;
    private StorageIdentityResult _lastResult = StorageIdentityResult.Matches;

    // Called once, after the start has verified all areas. Before that, nothing is verified.
    public void Open(Guid installationId) => _installationId = installationId;

    // All areas count, because a wrong one means that the setup is wrong.
    public bool IsVerified()
    {
        StorageIdentityResult result = StorageIdentityResult.Matches;
        StorageArea? failedArea = null;
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            result = StorageIdentityPolicy.Decide(
                _installationId is null ? StorageIdentityRecord.Unreadable : StorageIdentityRecord.Complete,
                StorageMarker.Read(storagePaths.GetAreaPath(area), area, _installationId),
                StoredFileEvidence.NothingListed);
            if (result != StorageIdentityResult.Matches)
            {
                failedArea = area;
                break;
            }
        }

        LogChange(result, failedArea);
        return failedArea is null;
    }

    // Only changes are logged, because every request and every pass of the worker asks.
    private void LogChange(StorageIdentityResult result, StorageArea? area)
    {
        lock (_lock)
        {
            if (result == _lastResult)
            {
                return;
            }

            _lastResult = result;
        }

        if (area is null)
        {
            logger.LogInformation("Storage was verified again. File operations and maintenance continue.");
        }
        else if (result == StorageIdentityResult.Uncertain)
        {
            logger.LogError(
                "It is uncertain whether the storage area {StorageArea} belongs to this installation, because its marker cannot be read. File operations and maintenance are stopped until a check succeeds.",
                area);
        }
        else
        {
            logger.LogCritical(
                "The storage area {StorageArea} does not belong to this installation. File operations and maintenance are stopped until a check succeeds. Check that the right volume is mounted.",
                area);
        }
    }
}
