using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// What storage maintenance remembers between its runs, in memory only. A run reads and changes it
// while it holds the maintenance lock. Losing it is harmless: the next run starts a new check.
//
// Another API process can do runs in between without a trace here. That is harmless too, because
// nothing in here allows a removal: it only says where to look next. Each file or record is checked
// again under its own locks directly before its removal, and a list of files to remove exists only
// after the circuit breaker approved a complete listing.
public sealed class StorageMaintenanceState(int entriesPerPartition = 100_000)
{
    // About the largest step while an area is listed. An area with fewer entries is listed at once.
    // Every step reads all names of the directory again, so many small steps would cost far more CPU
    // time in total.
    internal int EntriesPerPartition { get; } = entriesPerPartition;

    // The last temp file of a pass that used all its attempts and left files unchecked. The next
    // pass starts behind it. It only decides the order.
    internal StorageEntry? TempResumeAfter { get; set; }

    // Null unless the last run reached its time limit in the middle of a check.
    internal StorageMaintenanceCheck? UnfinishedCheck { get; set; }
}

// The passes of a check in their order.
internal enum StorageMaintenancePass
{
    Temp = 0,
    Records = 1,
    Quarantine = 2,
    Clean = 3,
    FailedScans = 4,
    DeletedRecords = 5,
    Finished = 6
}

// One pass over everything. It takes one run, or several if they reach their time limit.
internal sealed class StorageMaintenanceCheck
{
    public StorageMaintenancePass Pass { get; set; }

    // The report of the last run of this check. It contains the findings of all runs before it.
    public StorageMaintenanceReport? Report { get; set; }

    // A part could not be checked, so this check never counts as complete.
    public bool LeftUnchecked { get; set; }

    // The nil UUID is never generated, so it is a safe keyset starting point.
    public Guid LastRecordId { get; set; }

    public StorageAreaProgress Quarantine { get; } = new();

    public StorageAreaProgress Clean { get; } = new();

    public DateTimeOffset LastFailedScanCompletedAt { get; set; } = DateTimeOffset.MinValue;

    public Guid LastFailedScanId { get; set; }

    // Counts against MaximumActionsPerPass, which all runs of a check share.
    public int CountedFailedScans { get; set; }
}

// Progress of a check in quarantine or clean storage: first list the complete area, then act.
internal sealed class StorageAreaProgress
{
    // 0 until the listing starts.
    public int PartitionCount { get; private set; }

    public int NextPartition { get; set; }

    public UnreferencedSelection Listed { get; set; } = UnreferencedSelection.Empty;

    public long UnexpectedEntries { get; set; }

    // The listing went on in a later run, so its parts are from different times.
    public bool IsSplit { get; set; }

    // The candidates of the first listing while the area is listed again, otherwise null.
    public HashSet<string>? FirstListing { get; private set; }

    // Null until the circuit breaker decided over a complete listing. Then the files to process,
    // each of them once. It never holds more than MaximumActionsPerPass.
    public Queue<UnreferencedCandidate>? Approved { get; set; }

    public bool IsListed => PartitionCount > 0 && NextPartition == PartitionCount;

    public void StartListing(int partitionCount) => PartitionCount = partitionCount;

    public void ListAgain()
    {
        FirstListing = [.. Listed.Candidates.Select(candidate => candidate.EntryName)];
        Listed = UnreferencedSelection.Empty;
        UnexpectedEntries = 0;
        PartitionCount = 0;
        NextPartition = 0;
    }
}
