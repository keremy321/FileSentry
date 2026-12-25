using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StorageIdentityPolicyTests
{
    private const StorageIdentityResult Ok = StorageIdentityResult.Matches;
    private const StorageIdentityResult Create = StorageIdentityResult.CreateMarker;
    private const StorageIdentityResult Mismatch = StorageIdentityResult.Mismatch;
    private const StorageIdentityResult NoFiles = StorageIdentityResult.StoredFilesMissing;
    private const StorageIdentityResult Uncertain = StorageIdentityResult.Uncertain;

    // The complete table. The four results of a missing marker belong to the evidence NothingListed,
    // Found, NoneFound, and Unreadable. The evidence must not matter for any other marker.
    public static TheoryData<StorageIdentityRecord, StorageMarkerStatus, StorageIdentityResult[]> Table() => new()
    {
        { StorageIdentityRecord.Missing, StorageMarkerStatus.Matches, All(Mismatch) },
        { StorageIdentityRecord.Missing, StorageMarkerStatus.Foreign, All(Mismatch) },
        { StorageIdentityRecord.Missing, StorageMarkerStatus.Missing, [Create, Create, NoFiles, Uncertain] },
        { StorageIdentityRecord.Missing, StorageMarkerStatus.Unreadable, All(Uncertain) },
        { StorageIdentityRecord.CreatingMarkers, StorageMarkerStatus.Matches, All(Ok) },
        { StorageIdentityRecord.CreatingMarkers, StorageMarkerStatus.Foreign, All(Mismatch) },
        { StorageIdentityRecord.CreatingMarkers, StorageMarkerStatus.Missing, [Create, Create, NoFiles, Uncertain] },
        { StorageIdentityRecord.CreatingMarkers, StorageMarkerStatus.Unreadable, All(Uncertain) },
        { StorageIdentityRecord.Complete, StorageMarkerStatus.Matches, All(Ok) },
        { StorageIdentityRecord.Complete, StorageMarkerStatus.Foreign, All(Mismatch) },
        { StorageIdentityRecord.Complete, StorageMarkerStatus.Missing, All(Mismatch) },
        { StorageIdentityRecord.Complete, StorageMarkerStatus.Unreadable, All(Uncertain) },
        { StorageIdentityRecord.Unreadable, StorageMarkerStatus.Matches, All(Uncertain) },
        { StorageIdentityRecord.Unreadable, StorageMarkerStatus.Foreign, All(Uncertain) },
        { StorageIdentityRecord.Unreadable, StorageMarkerStatus.Missing, All(Uncertain) },
        { StorageIdentityRecord.Unreadable, StorageMarkerStatus.Unreadable, All(Uncertain) }
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void EveryCombination_HasTheExpectedResult(
        StorageIdentityRecord record,
        StorageMarkerStatus marker,
        StorageIdentityResult[] expected)
    {
        Assert.Equal(
            expected,
            Enum.GetValues<StoredFileEvidence>()
                .Select(evidence => StorageIdentityPolicy.Decide(record, marker, evidence)));
    }

    [Fact]
    public void TheTable_IsComplete() => Assert.Equal(
        Enum.GetValues<StorageIdentityRecord>().Length * Enum.GetValues<StorageMarkerStatus>().Length,
        Table().Count);

    [Fact]
    public void UnknownValues_AreUncertain()
    {
        Assert.Equal(Uncertain, StorageIdentityPolicy.Decide(
            (StorageIdentityRecord)99, StorageMarkerStatus.Missing, StoredFileEvidence.Found));
        Assert.Equal(Uncertain, StorageIdentityPolicy.Decide(
            StorageIdentityRecord.Complete, (StorageMarkerStatus)99, StoredFileEvidence.Found));
        Assert.Equal(Uncertain, StorageIdentityPolicy.Decide(
            StorageIdentityRecord.Missing, StorageMarkerStatus.Missing, (StoredFileEvidence)99));
    }

    // Otherwise the caller would pass "nothing listed" without looking.
    [Fact]
    public void Evidence_IsAskedForWheneverItCanChangeTheResult()
    {
        foreach (StorageIdentityRecord record in Enum.GetValues<StorageIdentityRecord>())
        {
            foreach (StorageMarkerStatus marker in Enum.GetValues<StorageMarkerStatus>())
            {
                bool matters = Enum.GetValues<StoredFileEvidence>()
                    .Select(evidence => StorageIdentityPolicy.Decide(record, marker, evidence))
                    .Distinct()
                    .Count() > 1;
                Assert.Equal(matters, StorageIdentityPolicy.NeedsEvidence(record, marker));
            }
        }
    }

    private static StorageIdentityResult[] All(StorageIdentityResult result) => [result, result, result, result];
}
