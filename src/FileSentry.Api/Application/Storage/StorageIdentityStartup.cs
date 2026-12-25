using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.Api.Application.Storage;

// Compares the ID in the database with the marker of each storage area before the API accepts
// requests, and creates both at the first start.
//
// Write order at the first start: check all areas, store the ID, create the missing markers, read all
// markers again, note in the database that they exist. Each step is on disk before the next one. After a
// crash, the next start finds the ID without that note, checks everything again, and continues.
public sealed class StorageIdentityStartup(
    FileSentryDbContext dbContext,
    StorageIdentityReader reader,
    StoragePathProvider storagePaths,
    StorageUseLock useLock,
    StorageIdentityGate gate,
    TimeProvider timeProvider,
    ILogger<StorageIdentityStartup> logger,
    StorageDisk? storageDisk = null)
{
    private readonly StorageDisk _disk = storageDisk ?? StorageDisk.Default;

    // Returns only if every area has the marker of this installation. Otherwise it throws a
    // StorageIdentityException, and the API must not start.
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        reader.EnsureSeparateAreas();
        bool isVerified = false;
        try
        {
            StorageInstallation? installation = await useLock.AcquireAsync(cancellationToken);
            // A normal start ends here, before the first and slow use of Entity Framework.
            if (installation is null || !reader.HasAllMarkersOf(installation.Id))
            {
                installation = await VerifyOrCreateAsync(cancellationToken);
            }

            gate.Open(installation);
            isVerified = true;
        }
        catch (Exception exception) when (StorageIdentityException.IsDatabaseFailure(exception))
        {
            // Database exceptions can carry connection details, so only their type is logged.
            logger.LogCritical(
                "The API does not start, because the database could not be used to check the storage ({ExceptionType}). Check that PostgreSQL is running and that the migrations were applied.",
                exception.GetType().Name);
            throw StorageIdentityException.Uncertain("The database could not be used");
        }
        finally
        {
            if (!isVerified)
            {
                await useLock.ReleaseAsync(CancellationToken.None);
            }
        }
    }

    private async Task<StorageInstallation> VerifyOrCreateAsync(CancellationToken cancellationToken)
    {
        StorageIdentity? identity = await reader.ReadIdentityAsync(cancellationToken);
        if (StorageIdentityReader.GetRecordState(identity) == StorageIdentityRecord.Complete)
        {
            await FindAreasWithoutMarkerAsync(identity, cancellationToken);
        }
        else
        {
            await CreateAsync(cancellationToken);
        }

        // Read as every later comparison does: PostgreSQL stores times less exactly.
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await StorageInstallation.ReadAsync(
                    (NpgsqlConnection)dbContext.Database.GetDbConnection(), cancellationToken)
                ?? throw StorageIdentityException.Uncertain("The database changed during the start");
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }

    // Several API processes can start at the same time. The lock lets one after the other do this.
    private async Task CreateAsync(CancellationToken cancellationToken)
    {
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            long key = StorageLockKeys.StorageIdentityKey;
            await dbContext.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({key})", cancellationToken);
            try
            {
                await CreateLockedAsync(cancellationToken);
            }
            finally
            {
                // Explicit, because a pooled connection keeps a session lock.
                await dbContext.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_unlock({key})",
                    CancellationToken.None);
            }
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }

    private async Task CreateLockedAsync(CancellationToken cancellationToken)
    {
        // Another process can have finished while this one waited.
        StorageIdentity? identity = await reader.ReadIdentityAsync(cancellationToken);
        IReadOnlyList<StorageArea> missing = await FindAreasWithoutMarkerAsync(identity, cancellationToken);
        if (identity is { MarkersCreatedAtUtc: not null })
        {
            return;
        }

        if (identity is null)
        {
            identity = new StorageIdentity
            {
                InstallationId = Guid.NewGuid(),
                CreatedAtUtc = timeProvider.GetUtcNow()
            };
            dbContext.StorageIdentities.Add(identity);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        foreach (StorageArea area in missing)
        {
            try
            {
                StorageMarker.Create(storagePaths.GetAreaPath(area), area, identity.InstallationId, _disk);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Filesystem exceptions carry storage paths, so only their type is logged.
                logger.LogError(
                    "The marker of the storage area {StorageArea} could not be created ({ExceptionType}, error {ErrorCode}).",
                    area,
                    exception.GetType().Name,
                    exception.HResult);
                throw StorageIdentityException.Uncertain($"The marker of the storage area {area} could not be created");
            }
        }

        // Read again: another installation may have used the same storage at the same time.
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageIdentityResult result = StorageIdentityPolicy.Decide(
                StorageIdentityRecord.Complete,
                StorageMarker.Read(storagePaths.GetAreaPath(area), area, identity.InstallationId),
                StoredFileEvidence.NothingListed);
            if (result != StorageIdentityResult.Matches)
            {
                throw StorageIdentityException.Create(result, area);
            }
        }

        identity.MarkersCreatedAtUtc = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("The storage areas were marked as the storage of this installation.");
    }

    // Throws if any area stops the start. A confirmed mismatch is reported before an uncertain area,
    // because it needs a repair.
    private async Task<IReadOnlyList<StorageArea>> FindAreasWithoutMarkerAsync(
        StorageIdentity? identity,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StorageAreaIdentity> areas = await reader.EvaluateAsync(identity, cancellationToken);
        StorageAreaIdentity? problem =
            areas.FirstOrDefault(area => area.Result
                is StorageIdentityResult.Mismatch or StorageIdentityResult.StoredFilesMissing)
            ?? areas.FirstOrDefault(area => area.Result
                is not (StorageIdentityResult.Matches or StorageIdentityResult.CreateMarker));
        if (problem is not null)
        {
            throw StorageIdentityException.Create(problem.Result, problem.Area);
        }

        return [.. areas.Where(area => area.Result == StorageIdentityResult.CreateMarker).Select(area => area.Area)];
    }
}
