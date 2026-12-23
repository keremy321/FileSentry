using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// Pure decision tables for storage maintenance. None of these decisions ever releases quota:
// record findings are report-only and only unreferenced or expired bytes become candidates.
public static class StorageReconciliationPolicy
{
    // Timestamps further than this in the future are never acted on.
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public static bool IsOldEnough(
        DateTimeOffset lastWriteUtc,
        DateTimeOffset now,
        TimeSpan minimumAge) => lastWriteUtc <= now - minimumAge;

    public static bool IsFutureTimestamp(DateTimeOffset lastWriteUtc, DateTimeOffset now) =>
        lastWriteUtc > now + FutureTolerance;

    public static StorageFinding DecideRecord(
        FileStorageState expectedState,
        StorageProbe expected,
        StorageProbe other,
        long sizeBytes)
    {
        if (expectedState is not (FileStorageState.Quarantine or FileStorageState.Clean))
        {
            throw new ArgumentOutOfRangeException(nameof(expectedState));
        }

        if (expected.Status == StorageProbeStatus.Unverifiable
            || other.Status == StorageProbeStatus.Unverifiable)
        {
            return StorageFinding.UnverifiableEntry;
        }

        if (expected.Status == StorageProbeStatus.Present)
        {
            if (expected.Length != sizeBytes)
            {
                return StorageFinding.SizeMismatch;
            }

            return other.Status == StorageProbeStatus.Present
                ? StorageFinding.DuplicateCopy
                : StorageFinding.Consistent;
        }

        if (other.Status == StorageProbeStatus.Present)
        {
            return expectedState == FileStorageState.Quarantine
                ? StorageFinding.MisplacedCopy
                : StorageFinding.UnpromotedCopy;
        }

        return StorageFinding.MissingBytes;
    }

    // Decides whether failed-scan retention may remove a record's bytes and release its charge.
    // Release requires positive observation in the record's own storage area: the expected
    // copy must be present with exactly the record's non-zero size, and any copy in the other
    // area must be absent or an exact-size duplicate. Anything else is reported and stays
    // charged: unverifiable copies (links, directories, missing parents, access denied),
    // missing or misplaced bytes (an empty or replaced volume, even beside a duplicate in the
    // other area), and size mismatches. Matching the non-zero size also rules out FIFOs and
    // device nodes, which report a length of 0 on Linux.
    public static StorageFinding DecideRetainedBytes(
        FileStorageState state,
        StorageProbe quarantine,
        StorageProbe clean,
        long sizeBytes)
    {
        if (quarantine.Status == StorageProbeStatus.Unverifiable
            || clean.Status == StorageProbeStatus.Unverifiable)
        {
            return StorageFinding.UnverifiableEntry;
        }

        (StorageProbe expected, StorageProbe other) = state == FileStorageState.Clean
            ? (clean, quarantine)
            : (quarantine, clean);
        if (expected.Status == StorageProbeStatus.Absent)
        {
            if (other.Status == StorageProbeStatus.Absent)
            {
                return StorageFinding.MissingBytes;
            }

            return state == FileStorageState.Clean
                ? StorageFinding.UnpromotedCopy
                : StorageFinding.MisplacedCopy;
        }

        if (sizeBytes <= 0
            || expected.Length != sizeBytes
            || (other.Status == StorageProbeStatus.Present && other.Length != sizeBytes))
        {
            return StorageFinding.SizeMismatch;
        }

        return StorageFinding.ExpiredFailedScan;
    }

    // Classifies a quarantine or clean entry with a valid generated name. rowState is the
    // storage state of the record with the same storage name, or null when none exists.
    public static StorageFinding DecideUnreferencedEntry(
        FileStorageState? rowState,
        DateTimeOffset lastWriteUtc,
        DateTimeOffset now,
        TimeSpan minimumAge)
    {
        if (rowState is not null && rowState != FileStorageState.Deleted)
        {
            // A charged record owns these bytes; the records pass reports on it.
            return StorageFinding.Consistent;
        }

        if (IsFutureTimestamp(lastWriteUtc, now))
        {
            return StorageFinding.FutureTimestamp;
        }

        if (!IsOldEnough(lastWriteUtc, now, minimumAge))
        {
            return StorageFinding.RecentEntry;
        }

        return rowState is null
            ? StorageFinding.OrphanedFile
            : StorageFinding.DeletedRecordFile;
    }

    // Classifies an entry with the temporary name of a promotion. A recent one next to a retained
    // record is normal: its promotion is running, or will be resumed and then removes it.
    public static StorageFinding DecidePromotionEntry(
        FileStorageState? rowState,
        DateTimeOffset lastWriteUtc,
        DateTimeOffset now,
        TimeSpan minimumAge)
    {
        if (rowState is null or FileStorageState.Deleted)
        {
            return DecideUnreferencedEntry(rowState, lastWriteUtc, now, minimumAge);
        }

        if (IsFutureTimestamp(lastWriteUtc, now))
        {
            return StorageFinding.FutureTimestamp;
        }

        return IsOldEnough(lastWriteUtc, now, minimumAge)
            ? StorageFinding.InterruptedPromotion
            : StorageFinding.Consistent;
    }

    public static StorageFinding DecideTempEntry(
        DateTimeOffset lastWriteUtc,
        DateTimeOffset now,
        TimeSpan minimumAge)
    {
        if (IsFutureTimestamp(lastWriteUtc, now))
        {
            return StorageFinding.FutureTimestamp;
        }

        return IsOldEnough(lastWriteUtc, now, minimumAge)
            ? StorageFinding.ExpiredTempFile
            : StorageFinding.RecentEntry;
    }
}
