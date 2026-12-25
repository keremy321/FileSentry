using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.Api.Application.Storage;

// Whether storage is the storage of this installation right now. Every operation on stored files asks
// directly before it uses storage, and stops if the answer is no.
//
// Each call reads the three small markers, so there is no old result, and work continues by itself once
// the right storage is back. A volume that is replaced between the answer and the use of a file is only
// noticed by the next call. Tests register a subclass to change storage directly after an answer.
//
// The database can be replaced too, for example by a restore while the API runs. So whoever removes files
// because of what the database says asks with its own connection, after it has read that.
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
    private volatile StorageInstallation? _installation;
    private volatile bool _isInstallationOther;
    private volatile bool _isLockLost;
    private volatile bool _hasFailed;

    public void Open(StorageInstallation installation) => _installation = installation;

    // Without the lock, the command --accept-storage can run next to this API.
    public void CloseUntilLocked() => _isLockLost = true;

    // Called with the lock, after each check of its connection. Only this opens the gate again. If the database
    // is replaced between the check and this call, the gate stays open until the next check. That is why
    // IsVerifiedAsync does not rely on it.
    public void Reopen(StorageInstallation? installation)
    {
        _isInstallationOther = _installation != installation;
        _isLockLost = false;
    }

    // Compares the ID in the database too. Call it after the records on which the caller acts were read, in
    // the same transaction: then they are from the database of this installation. The answer is the one of this
    // call, whatever other checks find at the same time.
    public async Task<bool> IsVerifiedAsync(FileSentryDbContext dbContext, CancellationToken cancellationToken)
    {
        bool isOther;
        // Does nothing within a transaction.
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            isOther = _installation != await StorageInstallation.ReadAsync(
                (NpgsqlConnection)dbContext.Database.GetDbConnection(), cancellationToken);
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }

        if (isOther)
        {
            // Never the opposite: this answer can be older than one that closed the gate.
            _isInstallationOther = true;
        }

        return IsVerified() && !isOther;
    }

    // All areas count, because a wrong one means that the setup is wrong.
    public virtual bool IsVerified()
    {
        if (_isLockLost)
        {
            // StorageUseLock logs this.
            _hasFailed = true;
            return false;
        }

        if (_installation is not StorageInstallation installation || _isInstallationOther)
        {
            _hasFailed = true;
            logger.Log(
                warningFilter.GetLevel("storage-identity-database", LogLevel.Critical, LogLevel.Debug),
                "Storage is not verified: the database was replaced, or other storage was accepted, after this API started. File operations and maintenance are stopped. Restart the API.");
            return false;
        }

        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageIdentityResult result = StorageIdentityPolicy.Decide(
                StorageIdentityRecord.Complete,
                StorageMarker.Read(storagePaths.GetAreaPath(area), area, installation.Id),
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
}
