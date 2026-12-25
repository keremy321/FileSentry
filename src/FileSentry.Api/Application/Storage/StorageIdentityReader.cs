using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FileSentry.Api.Application.Storage;

public sealed record StorageAreaIdentity(
    StorageArea Area,
    StorageMarkerStatus Marker,
    StoredFileEvidence Evidence,
    StorageIdentityResult Result);

// Reads the ID in the database and the markers, and applies StorageIdentityPolicy. It changes nothing.
public sealed class StorageIdentityReader(FileSentryDbContext dbContext, StoragePathProvider storagePaths)
{
    // Enough to find one stored file, unless nearly all are missing.
    internal const int MaximumCheckedFiles = 500;

    public Task<StorageIdentity?> ReadIdentityAsync(CancellationToken cancellationToken) =>
        dbContext.StorageIdentities.SingleOrDefaultAsync(cancellationToken);

    public bool HasAllMarkersOf(Guid installationId) => StorageIdentityPolicy.Areas.All(area =>
        StorageMarker.Read(storagePaths.GetAreaPath(area), area, installationId) == StorageMarkerStatus.Matches);

    public static StorageIdentityRecord GetRecordState(StorageIdentity? identity) => identity switch
    {
        null => StorageIdentityRecord.Missing,
        { MarkersCreatedAtUtc: null } => StorageIdentityRecord.CreatingMarkers,
        _ => StorageIdentityRecord.Complete
    };

    public async Task<IReadOnlyList<StorageAreaIdentity>> EvaluateAsync(
        StorageIdentity? identity,
        CancellationToken cancellationToken)
    {
        StorageIdentityRecord record = GetRecordState(identity);
        var areas = new List<StorageAreaIdentity>();
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageMarkerStatus marker = StorageMarker.Read(
                storagePaths.GetAreaPath(area), area, identity?.InstallationId);
            StoredFileEvidence evidence = StorageIdentityPolicy.NeedsEvidence(record, marker)
                ? await FindStoredFilesAsync(area, cancellationToken)
                : StoredFileEvidence.NothingListed;
            areas.Add(new StorageAreaIdentity(
                area, marker, evidence, StorageIdentityPolicy.Decide(record, marker, evidence)));
        }

        return areas;
    }

    // Looks for a limited number of the files that the database lists. Record IDs are random, so their
    // order is a random sample, and one file is found quickly in the right storage.
    public async Task<StoredFileEvidence> FindStoredFilesAsync(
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
            string path = area == StorageArea.Quarantine
                ? storagePaths.GetQuarantinePath(name)
                : storagePaths.GetCleanPath(name);
            StorageProbeStatus found = StorageInspector.Probe(path).Status;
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
    public void EnsureSeparateAreas()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var seen = new List<StorageEntryFacts>();
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            if (StorageInspector.DescribeTarget(storagePaths.GetAreaPath(area)) is not StorageEntryFacts facts)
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
}
