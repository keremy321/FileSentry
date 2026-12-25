using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StoragePartitionsTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(100_000, 1)]
    [InlineData(100_001, 16)]
    [InlineData(1_600_000, 16)]
    [InlineData(1_600_001, 256)]
    [InlineData(100_000_000, 256)]
    public void ChooseCount_KeepsSmallAreasInOnePart(long entries, int expected) =>
        Assert.Equal(expected, StoragePartitions.ChooseCount(entries, entriesPerPartition: 100_000));

    [Theory]
    [InlineData("0f3a", 0, 15)]
    [InlineData("a0", 10, 160)]
    [InlineData("ff", 15, 255)]
    [InlineData("9", 9, 0)]
    [InlineData("A0", 0, 0)]
    [InlineData("5G", 5, 0)]
    [InlineData("٣٣", 0, 0)]
    [InlineData(".hidden", 0, 0)]
    [InlineData("", 0, 0)]
    public void GetIndex_IsTheNumberInTheFirstDigits_OrZero(string name, int of16, int of256)
    {
        Assert.Equal(0, StoragePartitions.GetIndex(name, 1));
        Assert.Equal(of16, StoragePartitions.GetIndex(name, 16));
        Assert.Equal(of256, StoragePartitions.GetIndex(name, 256));
    }

    // The parts together must give the same decision as one listing.
    [Fact]
    public async Task SelectionsOfAllParts_AddUpToTheCompleteCounts_WithinTheMemoryLimit()
    {
        const int Limit = 5;
        StorageEntry[] entries = [.. Enumerable.Range(0, 1000).Select(_ => new StorageEntry(
            $"{Guid.NewGuid():N}{StoragePathProvider.StorageNameSuffix}",
            StorageEntryKind.RegularFile,
            1,
            DateTimeOffset.UnixEpoch))];
        UnreferencedSelection sum = UnreferencedSelection.Empty;
        for (int part = 0; part < 256; part++)
        {
            sum = sum.Add(
                await StorageCandidateSelector.SelectUnreferencedAsync(
                    entries.Where(entry => StoragePartitions.GetIndex(entry.Name, 256) == part),
                    StorageArea.Quarantine,
                    (_, _) => Task.FromResult<IReadOnlyDictionary<string, FileStorageState>>(
                        new Dictionary<string, FileStorageState>()),
                    DateTimeOffset.UtcNow,
                    TimeSpan.FromHours(1),
                    Limit,
                    (_, _, _) => { },
                    CancellationToken.None),
                Limit);
        }

        Assert.Equal(entries.Length, sum.CandidateCount);
        Assert.Equal(Limit + 1, sum.Candidates.Count);
    }
}
