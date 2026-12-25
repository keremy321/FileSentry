using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

public enum StorageIdentityRecord
{
    // The database has no ID yet: first start after an installation or upgrade.
    Missing = 0,

    // The ID is stored, but the creation of the markers did not finish.
    CreatingMarkers = 1,

    // All markers were created once.
    Complete = 2,

    Unreadable = 3
}

// Whether the area holds files that the database lists. Only asked for an area without a marker
// while markers may still be created.
public enum StoredFileEvidence
{
    // The database lists no file for the area.
    NothingListed = 0,

    Found = 1,

    // Files are listed, and none of the checked ones is there.
    NoneFound = 2,

    Unreadable = 3
}

public enum StorageIdentityResult
{
    Matches = 0,
    CreateMarker = 1,
    Mismatch = 2,

    // Like a mismatch, but none of the listed files is there instead of a marker that is wrong.
    StoredFilesMissing = 3,

    Uncertain = 4
}

// The complete decision table for one storage area. Only Matches and CreateMarker let the API start,
// and only if this holds for every area.
public static class StorageIdentityPolicy
{
    public static IReadOnlyList<StorageArea> Areas { get; } =
        [StorageArea.Temp, StorageArea.Quarantine, StorageArea.Clean];

    public static bool NeedsEvidence(StorageIdentityRecord record, StorageMarkerStatus marker) =>
        marker == StorageMarkerStatus.Missing
        && record is StorageIdentityRecord.Missing or StorageIdentityRecord.CreatingMarkers;

    public static StorageIdentityResult Decide(
        StorageIdentityRecord record,
        StorageMarkerStatus marker,
        StoredFileEvidence evidence) => (record, marker, evidence) switch
        {
            // Nothing can be compared.
            (StorageIdentityRecord.Unreadable, _, _) => StorageIdentityResult.Uncertain,
            (_, StorageMarkerStatus.Unreadable, _) => StorageIdentityResult.Uncertain,

            (_, StorageMarkerStatus.Foreign, _) => StorageIdentityResult.Mismatch,
            (StorageIdentityRecord.CreatingMarkers or StorageIdentityRecord.Complete,
                StorageMarkerStatus.Matches, _) => StorageIdentityResult.Matches,

            // The ID is stored before the first marker, so a marker without an ID is not from a crash.
            (StorageIdentityRecord.Missing, StorageMarkerStatus.Matches, _) => StorageIdentityResult.Mismatch,

            // It existed once, so this is other storage.
            (StorageIdentityRecord.Complete, StorageMarkerStatus.Missing, _) => StorageIdentityResult.Mismatch,

            (StorageIdentityRecord.Missing or StorageIdentityRecord.CreatingMarkers,
                StorageMarkerStatus.Missing,
                StoredFileEvidence.NothingListed or StoredFileEvidence.Found) => StorageIdentityResult.CreateMarker,
            (StorageIdentityRecord.Missing or StorageIdentityRecord.CreatingMarkers,
                StorageMarkerStatus.Missing,
                StoredFileEvidence.NoneFound) => StorageIdentityResult.StoredFilesMissing,

            _ => StorageIdentityResult.Uncertain
        };
}
