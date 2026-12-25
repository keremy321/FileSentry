using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// Whether storage is the storage of this installation right now. Every operation on stored files asks
// directly before it uses storage, and stops if the answer is no.
//
// Each call reads the three small markers, so there is no old result, and work continues by itself once
// the right storage is back. A volume that is replaced between the answer and the use of a file is only
// noticed by the next call. Tests register a subclass to change storage directly after an answer.
public class StorageIdentityGate(
    StoragePathProvider storagePaths,
    RepeatedWarningFilter warningFilter,
    ILogger<StorageIdentityGate> logger)
{
    public const string ErrorCode = "STORAGE_NOT_VERIFIED";
    public const string ErrorTitle = "Storage is not available";
    public const string ErrorDetail = "The file storage could not be verified. Try again later.";
    public const int RetryAfterSeconds = 60;

    // Null until the start has verified all areas.
    private volatile OpenedIdentity? _identity;
    private volatile bool _isDatabaseOther;
    private volatile bool _hasFailed;

    public void Open(Guid installationId) => _identity = new OpenedIdentity(installationId);

    // Called when the database was not reachable for a while. It can have been restored meanwhile.
    public void Compare(Guid? installationId) => _isDatabaseOther = _identity?.InstallationId != installationId;

    // All areas count, because a wrong one means that the setup is wrong.
    public virtual bool IsVerified()
    {
        if (_identity is not OpenedIdentity identity || _isDatabaseOther)
        {
            _hasFailed = true;
            logger.Log(
                warningFilter.GetLevel("storage-identity-database", LogLevel.Critical, LogLevel.Debug),
                "The database does not belong to the storage that this API was started with. File operations and maintenance are stopped. Restart the API.");
            return false;
        }

        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageIdentityResult result = StorageIdentityPolicy.Decide(
                StorageIdentityRecord.Complete,
                StorageMarker.Read(storagePaths.GetAreaPath(area), area, identity.InstallationId),
                StoredFileEvidence.NothingListed);
            if (result != StorageIdentityResult.Matches)
            {
                _hasFailed = true;
                LogFailure(result, area);
                return false;
            }
        }

        if (_hasFailed)
        {
            _hasFailed = false;
            logger.LogInformation("Storage was verified again. File operations and maintenance continue.");
        }

        return true;
    }

    // Every request and every pass of the worker asks, so a lasting problem is repeated only at intervals.
    private void LogFailure(StorageIdentityResult result, StorageArea area)
    {
        if (result == StorageIdentityResult.Uncertain)
        {
            logger.Log(
                warningFilter.GetLevel($"storage-identity-uncertain-{area}", LogLevel.Critical, LogLevel.Debug),
                "Storage is not verified: it is uncertain whether the storage area {StorageArea} belongs to this installation, because its marker cannot be read. File operations and maintenance are stopped until a check succeeds.",
                area);
        }
        else
        {
            logger.Log(
                warningFilter.GetLevel($"storage-identity-mismatch-{area}", LogLevel.Critical, LogLevel.Debug),
                "Storage is not verified: the storage area {StorageArea} does not belong to this installation. File operations and maintenance are stopped until a check succeeds. Check that the right volume is mounted.",
                area);
        }
    }

    private sealed record OpenedIdentity(Guid InstallationId);
}
