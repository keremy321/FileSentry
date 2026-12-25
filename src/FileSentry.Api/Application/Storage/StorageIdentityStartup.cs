using System.Data.Common;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FileSentry.Api.Application.Storage;

// Compares the ID in the database with the marker of each storage area before the API accepts
// requests, and creates both at the first start.
//
// Write order at the first start: check all areas, store the ID, create the missing markers, read all
// markers again, note in the database that they exist. Each step is on disk before the next one. After a
// crash, the next start finds the ID without that note, checks everything again, and continues.
public sealed class StorageIdentityStartup(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    TimeProvider timeProvider,
    ILogger<StorageIdentityStartup> logger,
    StorageDisk? storageDisk = null)
{
    // Enough to find one stored file, unless nearly all are missing.
    internal const int MaximumCheckedFiles = 500;

    private readonly StorageDisk _disk = storageDisk ?? StorageDisk.Default;

    // Returns only if every area has the marker of this installation. Otherwise it throws a
    // StorageIdentityException, and the API must not start.
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        EnsureSeparateAreas();
        try
        {
            StorageIdentity? identity = await ReadIdentityAsync(cancellationToken);
            if (GetRecordState(identity) == StorageIdentityRecord.Complete)
            {
                await EvaluateAsync(identity, cancellationToken);
                return;
            }

            await CreateAsync(cancellationToken);
        }
        catch (Exception exception) when (
            exception is DbException or DbUpdateException or TimeoutException
            || exception is InvalidOperationException { InnerException: DbException or TimeoutException })
        {
            // Database exceptions can carry connection details, so only their type is logged.
            logger.LogError(
                "The storage identity could not be read or stored in the database ({ExceptionType}).",
                exception.GetType().Name);
            throw StorageIdentityException.Uncertain("The database could not be used");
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
        StorageIdentity? identity = await ReadIdentityAsync(cancellationToken);
        IReadOnlyList<StorageArea> missing = await EvaluateAsync(identity, cancellationToken);
        if (GetRecordState(identity) == StorageIdentityRecord.Complete)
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
                StorageMarker.Create(GetPath(area), area, identity.InstallationId, _disk);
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
            StorageMarkerStatus marker = StorageMarker.Read(GetPath(area), area, identity.InstallationId);
            StorageIdentityResult result = StorageIdentityPolicy.Decide(
                StorageIdentityRecord.Complete,
                marker,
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

    // Changes nothing. Returns the areas whose marker may be created now, and throws if any area stops
    // the start. A confirmed mismatch is reported before an uncertain area, because it needs a repair.
    private async Task<IReadOnlyList<StorageArea>> EvaluateAsync(
        StorageIdentity? identity,
        CancellationToken cancellationToken)
    {
        StorageIdentityRecord record = GetRecordState(identity);
        var missing = new List<StorageArea>();
        StorageIdentityException? uncertain = null;
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageMarkerStatus marker = StorageMarker.Read(GetPath(area), area, identity?.InstallationId);
            StoredFileEvidence evidence = StorageIdentityPolicy.NeedsEvidence(record, marker)
                ? await FindStoredFilesAsync(area, cancellationToken)
                : StoredFileEvidence.NothingListed;
            StorageIdentityResult result = StorageIdentityPolicy.Decide(record, marker, evidence);
            switch (result)
            {
                case StorageIdentityResult.Matches:
                    break;
                case StorageIdentityResult.CreateMarker:
                    missing.Add(area);
                    break;
                case StorageIdentityResult.Uncertain:
                    uncertain ??= StorageIdentityException.Create(result, area);
                    break;
                default:
                    throw StorageIdentityException.Create(result, area);
            }
        }

        return uncertain is null ? missing : throw uncertain;
    }

    // Looks for a limited number of the files that the database lists. Record IDs are random, so their
    // order is a random sample, and one file is found quickly in the right storage.
    private async Task<StoredFileEvidence> FindStoredFilesAsync(
        StorageArea area,
        CancellationToken cancellationToken)
    {
        FileStorageState? state = area switch
        {
            StorageArea.Quarantine => FileStorageState.Quarantine,
            StorageArea.Clean => FileStorageState.Clean,
            // The database lists no temp files.
            _ => null
        };
        if (state is null)
        {
            return StoredFileEvidence.NothingListed;
        }

        List<string> names = await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.StorageState == state)
            .OrderBy(record => record.Id)
            .Take(MaximumCheckedFiles)
            .Select(record => record.StorageName)
            .ToListAsync(cancellationToken);
        bool anyMissing = false;
        bool anyUnreadable = false;
        foreach (string name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StorageProbeStatus found = StorageInspector.Probe(Path.Combine(GetPath(area), name)).Status;
            if (found == StorageProbeStatus.Present)
            {
                return StoredFileEvidence.Found;
            }

            anyUnreadable |= found == StorageProbeStatus.Unverifiable;
            // A promotion that crashed before its commit left the file in clean storage. That says
            // nothing about quarantine.
            anyMissing |= found == StorageProbeStatus.Absent
                && (area != StorageArea.Quarantine
                    || StorageInspector.Probe(storagePaths.GetCleanPath(name)).Status != StorageProbeStatus.Present);
        }

        return anyUnreadable
            ? StoredFileEvidence.Unreadable
            : anyMissing ? StoredFileEvidence.NoneFound : StoredFileEvidence.NothingListed;
    }

    // One directory has room for one marker only, and such a setup never worked.
    private void EnsureSeparateAreas()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var seen = new List<StorageEntryFacts>();
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            if (StorageInspector.DescribeTarget(GetPath(area)) is not StorageEntryFacts facts)
            {
                throw StorageIdentityException.Create(StorageIdentityResult.Uncertain, area);
            }

            if (seen.Any(facts.IsSameFile))
            {
                throw new InvalidOperationException(
                    "Two storage areas are the same directory. Give each its own directory or volume.");
            }

            seen.Add(facts);
        }
    }

    private Task<StorageIdentity?> ReadIdentityAsync(CancellationToken cancellationToken) =>
        dbContext.StorageIdentities.SingleOrDefaultAsync(cancellationToken);

    private static StorageIdentityRecord GetRecordState(StorageIdentity? identity) => identity switch
    {
        null => StorageIdentityRecord.Missing,
        { MarkersCreatedAtUtc: null } => StorageIdentityRecord.CreatingMarkers,
        _ => StorageIdentityRecord.Complete
    };

    private string GetPath(StorageArea area) => area switch
    {
        StorageArea.Temp => storagePaths.TempRootPath,
        StorageArea.Quarantine => storagePaths.QuarantineRootPath,
        StorageArea.Clean => storagePaths.CleanRootPath,
        _ => throw new ArgumentOutOfRangeException(nameof(area))
    };
}
