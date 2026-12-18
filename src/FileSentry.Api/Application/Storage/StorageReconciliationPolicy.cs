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
    // Release requires positive observation: no copy may be unverifiable (a link, a directory,
    // a missing parent, access denied), and at least one copy must be present with exactly the
    // record's size. Absent bytes are MissingBytes and stay charged, so an empty or replaced
    // volume can never release quota. Matching the non-zero recorded size also rules out FIFOs
    // and device nodes, which report a length of 0 on Linux.
    public static StorageFinding DecideRetainedBytes(
        StorageProbe quarantine,
        StorageProbe clean,
        long sizeBytes)
    {
        if (quarantine.Status == StorageProbeStatus.Unverifiable
            || clean.Status == StorageProbeStatus.Unverifiable)
        {
            return StorageFinding.UnverifiableEntry;
        }

        if (quarantine.Status == StorageProbeStatus.Absent
            && clean.Status == StorageProbeStatus.Absent)
        {
            return StorageFinding.MissingBytes;
        }

        bool observed = sizeBytes > 0
            && ((quarantine.Status == StorageProbeStatus.Present && quarantine.Length == sizeBytes)
                || (clean.Status == StorageProbeStatus.Present && clean.Length == sizeBytes));
        return observed ? StorageFinding.ExpiredFailedScan : StorageFinding.SizeMismatch;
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
