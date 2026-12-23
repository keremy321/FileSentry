using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// EntryName is the name found in the area. It differs from StorageName, the name of the record's
// bytes, only for the temporary copy of a promotion.
public sealed record UnreferencedCandidate(
    string EntryName,
    string StorageName,
    Guid FileId,
    StorageFinding Finding)
{
    public bool IsPromotionCopy => EntryName != StorageName;
}

public sealed record UnreferencedSelection(
    IReadOnlyList<UnreferencedCandidate> Candidates,
    long OrphanedCount,
    long DeletedRecordFileCount,
    long InterruptedPromotionCount)
{
    public long CandidateCount =>
        OrphanedCount + DeletedRecordFileCount + InterruptedPromotionCount;
}

public sealed record TempSelection(
    IReadOnlyList<StorageEntry> OldestCandidates,
    long ExpiredCount);

// Streaming selection over a storage area's entries. Memory is bounded by the batch size and
// the per-pass action limit, never by the number of entries: candidates beyond the retained
// limit are only counted, and every other entry is reported through a callback and discarded.
public static class StorageCandidateSelector
{
    public const int BatchSize = 500;

    public delegate Task<IReadOnlyDictionary<string, FileStorageState>> StorageStateLookup(
        IReadOnlyList<string> storageNames,
        CancellationToken cancellationToken);

    // Retains at most maximumActions + 1 candidates, which is enough for the circuit-breaker
    // decision (CandidateCount > maximumActions) while the counts stay exact. Temporary copies of
    // promotions are expected only in clean storage.
    public static async Task<UnreferencedSelection> SelectUnreferencedAsync(
        IEnumerable<StorageEntry> entries,
        StorageArea area,
        StorageStateLookup lookupStates,
        DateTimeOffset now,
        TimeSpan minimumAge,
        int maximumActions,
        Action<StorageFinding, Guid?> onFinding,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumActions);
        int retainLimit = maximumActions + 1;
        var candidates = new List<UnreferencedCandidate>(Math.Min(retainLimit, BatchSize));
        long orphanedCount = 0;
        long deletedRecordFileCount = 0;
        long interruptedPromotionCount = 0;
        var valid = new List<(StorageEntry Entry, string StorageName, Guid FileId)>(BatchSize);
        var names = new List<string>(BatchSize);

        foreach (StorageEntry[] batch in entries.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            valid.Clear();
            names.Clear();
            foreach (StorageEntry entry in batch)
            {
                if (entry.Kind == StorageEntryKind.Unverifiable)
                {
                    onFinding(StorageFinding.UnverifiableEntry, null);
                }
                else if (entry.Kind == StorageEntryKind.RegularFile
                    && TryGetStorageName(entry.Name, area, out string storageName, out Guid fileId))
                {
                    valid.Add((entry, storageName, fileId));
                    names.Add(storageName);
                }
                else
                {
                    onFinding(StorageFinding.UnexpectedEntry, null);
                }
            }

            if (valid.Count == 0)
            {
                continue;
            }

            IReadOnlyDictionary<string, FileStorageState> states =
                await lookupStates(names, cancellationToken);
            foreach ((StorageEntry entry, string storageName, Guid fileId) in valid)
            {
                FileStorageState? state = states.TryGetValue(storageName, out FileStorageState found)
                    ? found
                    : null;
                StorageFinding finding = entry.Name == storageName
                    ? StorageReconciliationPolicy.DecideUnreferencedEntry(
                        state,
                        entry.LastWriteUtc,
                        now,
                        minimumAge)
                    : StorageReconciliationPolicy.DecidePromotionEntry(
                        state,
                        entry.LastWriteUtc,
                        now,
                        minimumAge);
                switch (finding)
                {
                    case StorageFinding.Consistent:
                        break;
                    case StorageFinding.OrphanedFile:
                    case StorageFinding.DeletedRecordFile:
                    case StorageFinding.InterruptedPromotion:
                        if (finding == StorageFinding.OrphanedFile)
                        {
                            orphanedCount++;
                        }
                        else if (finding == StorageFinding.DeletedRecordFile)
                        {
                            deletedRecordFileCount++;
                        }
                        else
                        {
                            interruptedPromotionCount++;
                        }

                        if (candidates.Count < retainLimit)
                        {
                            candidates.Add(new UnreferencedCandidate(
                                entry.Name,
                                storageName,
                                fileId,
                                finding));
                        }

                        break;
                    default:
                        onFinding(finding, fileId);
                        break;
                }
            }
        }

        return new UnreferencedSelection(
            candidates,
            orphanedCount,
            deletedRecordFileCount,
            interruptedPromotionCount);
    }

    private static bool TryGetStorageName(
        string entryName,
        StorageArea area,
        out string storageName,
        out Guid fileId)
    {
        storageName = entryName;
        if (StoragePathProvider.TryParseStorageName(entryName, out fileId))
        {
            return true;
        }

        if (area != StorageArea.Clean
            || !StoragePathProvider.TryParsePromotionName(entryName, out fileId))
        {
            return false;
        }

        storageName = entryName[..^StoragePathProvider.PromotionNameSuffix.Length];
        return true;
    }

    // Keeps the maximumActions oldest expired temp files in a bounded max-heap, so selection
    // is O(n log k) time and O(k) memory. Active uploads registered in this process are
    // reported as in flight and never become candidates.
    public static TempSelection SelectExpiredTemp(
        IEnumerable<StorageEntry> entries,
        Func<string, bool> isActiveUpload,
        DateTimeOffset now,
        TimeSpan minimumAge,
        int maximumActions,
        Action<StorageFinding> onFinding,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumActions);
        // The root of the heap is the newest retained entry, which is evicted first.
        var oldest = new PriorityQueue<StorageEntry, (DateTimeOffset LastWriteUtc, string Name)>(
            Comparer<(DateTimeOffset LastWriteUtc, string Name)>.Create(CompareNewestFirst));
        long expiredCount = 0;
        long processed = 0;

        foreach (StorageEntry entry in entries)
        {
            if (processed++ % BatchSize == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (entry.Kind == StorageEntryKind.Unverifiable)
            {
                onFinding(StorageFinding.UnverifiableEntry);
                continue;
            }

            if (entry.Kind != StorageEntryKind.RegularFile
                || !StoragePathProvider.IsTempName(entry.Name))
            {
                onFinding(StorageFinding.UnexpectedEntry);
                continue;
            }

            if (isActiveUpload(entry.Name))
            {
                onFinding(StorageFinding.InFlightEntry);
                continue;
            }

            StorageFinding finding = StorageReconciliationPolicy.DecideTempEntry(
                entry.LastWriteUtc,
                now,
                minimumAge);
            if (finding != StorageFinding.ExpiredTempFile)
            {
                onFinding(finding);
                continue;
            }

            expiredCount++;
            (DateTimeOffset, string) priority = (entry.LastWriteUtc, entry.Name);
            if (oldest.Count < maximumActions)
            {
                oldest.Enqueue(entry, priority);
            }
            else if (oldest.TryPeek(out _, out (DateTimeOffset, string) newestRetained)
                && CompareNewestFirst(priority, newestRetained) > 0)
            {
                oldest.DequeueEnqueue(entry, priority);
            }
        }

        var selected = new StorageEntry[oldest.Count];
        for (int index = selected.Length - 1; index >= 0; index--)
        {
            selected[index] = oldest.Dequeue();
        }

        return new TempSelection(selected, expiredCount);
    }

    // Orders newer entries first; ties are broken by ordinal name for determinism.
    private static int CompareNewestFirst(
        (DateTimeOffset LastWriteUtc, string Name) left,
        (DateTimeOffset LastWriteUtc, string Name) right)
    {
        int byTime = right.LastWriteUtc.CompareTo(left.LastWriteUtc);
        return byTime != 0 ? byTime : string.CompareOrdinal(right.Name, left.Name);
    }
}
