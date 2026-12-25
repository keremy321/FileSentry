using System.Text;
using FileSentry.Api.Infrastructure.Options;

namespace FileSentry.Api.Application.Storage;

public enum StorageMaintenanceOutcome
{
    // Also the value until the run ends, so that a forgotten case never looks like a good run.
    Failed = 0,

    // Everything was checked. The circuit breaker or a limit can still have prevented removals.
    Complete = 1,

    // A part was not checked, or not yet: the next run continues after the time limit.
    Incomplete = 2,

    // Another run holds the lock.
    Skipped = 3,

    // The API stopped during the run. The metrics count it as incomplete.
    Stopped = 4
}

// Counts of detected and resolved findings. If a check needs several runs, the report of each run
// also contains the numbers of the runs before it. A report does not change after its run. Counters
// are 64-bit because the number of entries in a storage area is not bounded by per-owner quotas.
public sealed class StorageMaintenanceReport
{
    private static readonly int FindingCount = Enum.GetValues<StorageFinding>().Length;

    private readonly long[] _detected = new long[FindingCount];
    private readonly long[] _resolved = new long[FindingCount];
    private readonly long[] _resolvedEarlier = new long[FindingCount];

    public required string CorrelationId { get; init; }

    public required StorageMaintenanceMode Mode { get; init; }

    public bool LockAcquired { get; internal set; }

    public StorageMaintenanceOutcome Outcome { get; internal set; }

    public TimeSpan Duration { get; internal set; }

    public long TotalResolved => _resolved.Sum();

    internal long TotalDetected => _detected.Sum();

    public long Detected(StorageFinding finding) => _detected[Index(finding)];

    public long Resolved(StorageFinding finding) => _resolved[Index(finding)];

    // Without the earlier runs of the same check.
    internal long ResolvedInThisRun(StorageFinding finding) =>
        Resolved(finding) - _resolvedEarlier[Index(finding)];

    internal void ContinueFrom(StorageMaintenanceReport earlier)
    {
        earlier._detected.CopyTo(_detected, 0);
        earlier._resolved.CopyTo(_resolved, 0);
        earlier._resolved.CopyTo(_resolvedEarlier, 0);
    }

    internal void Detect(StorageFinding finding, long count = 1)
    {
        if (finding != StorageFinding.Consistent && count > 0)
        {
            _detected[Index(finding)] += count;
        }
    }

    internal void Resolve(StorageFinding finding)
    {
        if (finding != StorageFinding.Consistent)
        {
            _resolved[Index(finding)]++;
        }
    }

    // Controlled summary built only from enum names and integers, e.g. "OrphanedFile=2/1".
    internal string FormatFindings()
    {
        var builder = new StringBuilder();
        foreach (StorageFinding finding in Enum.GetValues<StorageFinding>())
        {
            long detected = Detected(finding);
            if (detected == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(finding).Append('=').Append(detected);
            long resolved = Resolved(finding);
            if (resolved > 0)
            {
                builder.Append('/').Append(resolved);
            }
        }

        return builder.Length == 0 ? "none" : builder.ToString();
    }

    private static int Index(StorageFinding finding)
    {
        int index = (int)finding;
        if (index < 0 || index >= FindingCount)
        {
            throw new ArgumentOutOfRangeException(nameof(finding));
        }

        return index;
    }
}
