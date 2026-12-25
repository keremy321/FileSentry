using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StorageCandidateSelectorTests
{
    private const int LargeEntryCount = 100_000;

    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(60);
    private static readonly IReadOnlyDictionary<string, FileStorageState> NoRows =
        new Dictionary<string, FileStorageState>();

    [Fact]
    public async Task SelectUnreferenced_LargeEnumeration_RetainsBoundedCandidatesAndExactCounts()
    {
        const int limit = 100;
        var counts = new FindingCounter();
        var lookups = new LookupRecorder(NoRows);

        UnreferencedSelection selection = await StorageCandidateSelector.SelectUnreferencedAsync(
            StreamEntries(LargeEntryCount, index => StorageEntryFor(index, ".quarantine", -120)),
            StorageArea.Quarantine,
            lookups.LookupAsync,
            Now,
            MinimumAge,
            limit,
            (finding, _, _) => counts.Add(finding),
            CancellationToken.None);

        Assert.Equal(limit + 1, selection.Candidates.Count);
        Assert.Equal(LargeEntryCount, selection.OrphanedCount);
        Assert.Equal(0, selection.DeletedRecordFileCount);
        Assert.True(selection.CandidateCount > limit);
        Assert.All(selection.Candidates, candidate =>
            Assert.Equal(StorageFinding.OrphanedFile, candidate.Finding));
        Assert.Equal(LargeEntryCount, lookups.TotalNames);
        Assert.True(lookups.MaximumBatch <= StorageCandidateSelector.BatchSize);
        Assert.Equal(0, counts.Total);
    }

    [Fact]
    public async Task SelectUnreferenced_ClassifiesEveryEntryKind()
    {
        var deletedName = $"{Guid.NewGuid():N}.quarantine";
        var liveName = $"{Guid.NewGuid():N}.quarantine";
        var orphanName = $"{Guid.NewGuid():N}.quarantine";
        var rows = new Dictionary<string, FileStorageState>
        {
            [deletedName] = FileStorageState.Deleted,
            [liveName] = FileStorageState.Clean
        };
        StorageEntry[] entries =
        [
            new(orphanName, StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(deletedName, StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(liveName, StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.RegularFile, 1, Now.AddMinutes(-1)),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.RegularFile, 1, Now.AddHours(1)),
            new("evil-name.pdf", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new($"{Guid.NewGuid():N}".ToUpperInvariant() + ".quarantine", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.SymbolicLink, 0, default),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.Directory, 0, default),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.Unverifiable, 0, default)
        ];
        var counts = new FindingCounter();

        UnreferencedSelection selection = await StorageCandidateSelector.SelectUnreferencedAsync(
            entries,
            StorageArea.Quarantine,
            new LookupRecorder(rows).LookupAsync,
            Now,
            MinimumAge,
            10,
            (finding, _, _) => counts.Add(finding),
            CancellationToken.None);

        Assert.Equal(1, selection.OrphanedCount);
        Assert.Equal(1, selection.DeletedRecordFileCount);
        Assert.Equal(
            [orphanName, deletedName],
            selection.Candidates.Select(candidate => candidate.StorageName));
        Assert.Equal(1, counts[StorageFinding.RecentEntry]);
        Assert.Equal(1, counts[StorageFinding.FutureTimestamp]);
        Assert.Equal(4, counts[StorageFinding.UnexpectedEntry]);
        Assert.Equal(1, counts[StorageFinding.UnverifiableEntry]);
    }

    [Theory]
    [InlineData(StorageArea.Clean)]
    [InlineData(StorageArea.Quarantine)]
    public async Task SelectUnreferenced_RecognizesPromotionCopies_OnlyInCleanStorage(StorageArea area)
    {
        string deletedName = $"{Guid.NewGuid():N}.quarantine";
        string liveName = $"{Guid.NewGuid():N}.quarantine";
        string recentName = $"{Guid.NewGuid():N}.quarantine";
        string futureName = $"{Guid.NewGuid():N}.quarantine";
        string orphanName = $"{Guid.NewGuid():N}.quarantine";
        var rows = new Dictionary<string, FileStorageState>
        {
            [deletedName] = FileStorageState.Deleted,
            [liveName] = FileStorageState.Clean,
            [recentName] = FileStorageState.Quarantine,
            [futureName] = FileStorageState.Quarantine
        };
        StorageEntry[] entries =
        [
            // The record's own bytes next to its leftover copy.
            new(liveName, StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(liveName + ".promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(recentName + ".promoting", StorageEntryKind.RegularFile, 1, Now.AddMinutes(-1)),
            new(futureName + ".promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(1)),
            new(deletedName + ".promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(orphanName + ".promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new(orphanName + ".promoting.promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(-2)),
            new("other.promoting", StorageEntryKind.RegularFile, 1, Now.AddHours(-2))
        ];
        var counts = new FindingCounter();

        UnreferencedSelection selection = await StorageCandidateSelector.SelectUnreferencedAsync(
            entries,
            area,
            new LookupRecorder(rows).LookupAsync,
            Now,
            MinimumAge,
            10,
            (finding, _, _) => counts.Add(finding),
            CancellationToken.None);

        if (area == StorageArea.Quarantine)
        {
            Assert.Equal(0, selection.CandidateCount);
            Assert.Equal(7, counts[StorageFinding.UnexpectedEntry]);
            return;
        }

        Assert.Equal(1, selection.InterruptedPromotionCount);
        Assert.Equal(1, selection.DeletedRecordFileCount);
        Assert.Equal(1, selection.OrphanedCount);
        Assert.Equal(3, selection.CandidateCount);
        Assert.Equal([liveName, deletedName, orphanName], selection.Candidates.Select(candidate => candidate.StorageName));
        Assert.All(selection.Candidates, candidate =>
        {
            Assert.True(candidate.IsPromotionCopy);
            Assert.Equal(candidate.StorageName + ".promoting", candidate.EntryName);
        });
        Assert.Equal(1, counts[StorageFinding.FutureTimestamp]);
        Assert.Equal(2, counts[StorageFinding.UnexpectedEntry]);
        Assert.Equal(3, counts.Total);
    }

    [Fact]
    public async Task SelectUnreferenced_ChecksCancellationPerBatch()
    {
        using var cancellation = new CancellationTokenSource();
        int produced = 0;

        IEnumerable<StorageEntry> Entries()
        {
            for (int index = 0; index < LargeEntryCount; index++)
            {
                produced++;
                if (produced == StorageCandidateSelector.BatchSize)
                {
                    cancellation.Cancel();
                }

                yield return StorageEntryFor(index, ".quarantine", -120);
            }
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StorageCandidateSelector.SelectUnreferencedAsync(
                Entries(),
                StorageArea.Quarantine,
                new LookupRecorder(NoRows).LookupAsync,
                Now,
                MinimumAge,
                10,
                (_, _, _) => { },
                cancellation.Token));
        Assert.True(produced <= 2 * StorageCandidateSelector.BatchSize);
    }

    [Fact]
    public void SelectExpiredTemp_LargeEnumeration_KeepsOnlyTheOldestWithinLimit()
    {
        const int limit = 100;
        var counts = new FindingCounter();

        // Ages are a permutation, so the oldest entries are spread across the enumeration.
        TempSelection selection = StorageCandidateSelector.SelectExpiredTemp(
            StreamEntries(
                LargeEntryCount,
                index => StorageEntryFor(index, ".tmp", -120 - ((index * 7919L) % LargeEntryCount))),
            _ => false,
            Now,
            MinimumAge,
            limit,
            resumeAfter: null,
            counts.Add,
            CancellationToken.None);

        Assert.Equal(LargeEntryCount, selection.ExpiredCount);
        Assert.Equal(limit, selection.OldestCandidates.Count);
        DateTimeOffset[] selectedTimes = [.. selection.OldestCandidates.Select(entry => entry.LastWriteUtc)];
        Assert.Equal(selectedTimes.Order(), selectedTimes);
        DateTimeOffset expectedNewestSelected = Now.AddMinutes(-120 - (LargeEntryCount - limit));
        Assert.Equal(Now.AddMinutes(-120 - (LargeEntryCount - 1)), selectedTimes[0]);
        Assert.Equal(expectedNewestSelected, selectedTimes[^1]);
        Assert.Equal(0, counts.Total);
    }

    // Index 0 is the oldest entry. Entries 4 and 5 have the same time, so their names decide.
    [Theory]
    [InlineData(null, new[] { 0, 1, 2 })]
    [InlineData(2, new[] { 3, 4, 5 })]
    [InlineData(4, new[] { 5, 6, 7 })]
    [InlineData(6, new[] { 7, 0, 1 })]
    [InlineData(7, new[] { 0, 1, 2 })]
    public void SelectExpiredTemp_ContinuesAfterThePosition_AndThenWithTheOldest(
        int? resumeAfter,
        int[] expected)
    {
        long[] ages = [900, 800, 700, 600, 500, 500, 400, 300];
        StorageEntry[] entries = [.. ages.Select((age, index) => StorageEntryFor(index, ".tmp", -age))];
        StorageEntry? position = resumeAfter is int last ? entries[last] : null;

        // The order of the directory does not matter.
        foreach (IEnumerable<StorageEntry> listing in new[] { entries, entries.Reverse() })
        {
            TempSelection selection = StorageCandidateSelector.SelectExpiredTemp(
                listing,
                _ => false,
                Now,
                MinimumAge,
                expected.Length,
                position,
                _ => { },
                CancellationToken.None);

            Assert.Equal(expected.Select(index => entries[index]), selection.OldestCandidates);
            Assert.Equal(entries.Length, selection.ExpiredCount);
        }
    }

    [Fact]
    public void SelectExpiredTemp_ClassifiesEntriesAndSkipsRegisteredUploads()
    {
        var registry = new ActiveUploadRegistry();
        string registered = $"{Guid.NewGuid():N}.tmp";
        string expired = $"{Guid.NewGuid():N}.tmp";
        using ActiveUploadRegistry.Lease lease = registry.Register(registered);
        StorageEntry[] entries =
        [
            new(registered, StorageEntryKind.RegularFile, 1, Now.AddDays(-30)),
            new(expired, StorageEntryKind.RegularFile, 1, Now.AddDays(-30)),
            new($"{Guid.NewGuid():N}.tmp", StorageEntryKind.RegularFile, 1, Now.AddMinutes(-5)),
            new($"{Guid.NewGuid():N}.tmp", StorageEntryKind.RegularFile, 1, Now.AddDays(1)),
            new($"{Guid.NewGuid():N}.quarantine", StorageEntryKind.RegularFile, 1, Now.AddDays(-30)),
            new($"{Guid.NewGuid():N}.tmp", StorageEntryKind.SymbolicLink, 0, default),
            new($"{Guid.NewGuid():N}.tmp", StorageEntryKind.Unverifiable, 0, default)
        ];
        var counts = new FindingCounter();

        TempSelection selection = StorageCandidateSelector.SelectExpiredTemp(
            entries,
            registry.IsActive,
            Now,
            MinimumAge,
            10,
            resumeAfter: null,
            counts.Add,
            CancellationToken.None);

        Assert.Equal(1, selection.ExpiredCount);
        Assert.Equal(expired, Assert.Single(selection.OldestCandidates).Name);
        Assert.Equal(1, counts[StorageFinding.InFlightEntry]);
        Assert.Equal(1, counts[StorageFinding.RecentEntry]);
        Assert.Equal(1, counts[StorageFinding.FutureTimestamp]);
        Assert.Equal(2, counts[StorageFinding.UnexpectedEntry]);
        Assert.Equal(1, counts[StorageFinding.UnverifiableEntry]);
    }

    [Fact]
    public void ActiveUploadRegistry_ProtectsOnlyWhileLeaseIsHeld()
    {
        var registry = new ActiveUploadRegistry();
        string name = $"{Guid.NewGuid():N}.tmp";
        StorageEntry[] entries = [new(name, StorageEntryKind.RegularFile, 1, Now.AddDays(-30))];

        ActiveUploadRegistry.Lease lease = registry.Register(name);
        Assert.True(registry.IsActive(name));
        Assert.Throws<InvalidOperationException>(() => registry.Register(name));
        Assert.Empty(Select().OldestCandidates);

        lease.Dispose();
        lease.Dispose();
        Assert.False(registry.IsActive(name));
        Assert.Equal(name, Assert.Single(Select().OldestCandidates).Name);

        TempSelection Select() => StorageCandidateSelector.SelectExpiredTemp(
            entries,
            registry.IsActive,
            Now,
            MinimumAge,
            10,
            resumeAfter: null,
            _ => { },
            CancellationToken.None);
    }

    private static IEnumerable<StorageEntry> StreamEntries(int count, Func<int, StorageEntry> create)
    {
        for (int index = 0; index < count; index++)
        {
            yield return create(index);
        }
    }

    private static StorageEntry StorageEntryFor(int index, string suffix, long ageMinutes) => new(
        $"{new Guid(index, 0, 0, new byte[8]):N}{suffix}",
        StorageEntryKind.RegularFile,
        1,
        Now.AddMinutes(ageMinutes));

    private sealed class LookupRecorder(IReadOnlyDictionary<string, FileStorageState> rows)
    {
        public long TotalNames { get; private set; }

        public int MaximumBatch { get; private set; }

        public Task<IReadOnlyDictionary<string, FileStorageState>> LookupAsync(
            IReadOnlyList<string> names,
            CancellationToken cancellationToken)
        {
            TotalNames += names.Count;
            MaximumBatch = Math.Max(MaximumBatch, names.Count);
            IReadOnlyDictionary<string, FileStorageState> found = names
                // A file and its promotion copy share one record, as in the database query.
                .Distinct()
                .Where(rows.ContainsKey)
                .ToDictionary(name => name, name => rows[name], StringComparer.Ordinal);
            return Task.FromResult(found);
        }
    }

    private sealed class FindingCounter
    {
        private readonly Dictionary<StorageFinding, long> _counts = [];

        public long Total => _counts.Values.Sum();

        public long this[StorageFinding finding] => _counts.GetValueOrDefault(finding);

        public void Add(StorageFinding finding) =>
            _counts[finding] = _counts.GetValueOrDefault(finding) + 1;
    }
}
