using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StorageReconciliationPolicyTests
{
    private const long Size = 100;

    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(60);

    private static readonly StorageProbe Present = StorageProbe.Present(Size, Now);
    private static readonly StorageProbe WrongSize = StorageProbe.Present(Size + 1, Now);
    private static readonly StorageProbe Absent = StorageProbe.Absent;
    private static readonly StorageProbe Unverifiable = StorageProbe.Unverifiable;

    public static TheoryData<FileStorageState, StorageProbe, StorageProbe, StorageFinding> RecordCases => new()
    {
        { FileStorageState.Quarantine, Unverifiable, Absent, StorageFinding.UnverifiableEntry },
        { FileStorageState.Quarantine, Present, Unverifiable, StorageFinding.UnverifiableEntry },
        { FileStorageState.Clean, Absent, Unverifiable, StorageFinding.UnverifiableEntry },
        { FileStorageState.Quarantine, Present, Absent, StorageFinding.Consistent },
        { FileStorageState.Clean, Present, Absent, StorageFinding.Consistent },
        { FileStorageState.Quarantine, WrongSize, Absent, StorageFinding.SizeMismatch },
        { FileStorageState.Clean, WrongSize, Present, StorageFinding.SizeMismatch },
        { FileStorageState.Quarantine, Present, Present, StorageFinding.DuplicateCopy },
        { FileStorageState.Clean, Present, WrongSize, StorageFinding.DuplicateCopy },
        { FileStorageState.Quarantine, Absent, Present, StorageFinding.MisplacedCopy },
        { FileStorageState.Clean, Absent, Present, StorageFinding.UnpromotedCopy },
        { FileStorageState.Quarantine, Absent, Absent, StorageFinding.MissingBytes },
        { FileStorageState.Clean, Absent, Absent, StorageFinding.MissingBytes }
    };

    [Theory]
    [MemberData(nameof(RecordCases))]
    public void DecideRecord_FollowsDecisionTable(
        FileStorageState state,
        StorageProbe expected,
        StorageProbe other,
        StorageFinding finding)
    {
        Assert.Equal(finding, StorageReconciliationPolicy.DecideRecord(state, expected, other, Size));
    }

    [Fact]
    public void DecideRecord_RejectsDeletedState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            StorageReconciliationPolicy.DecideRecord(FileStorageState.Deleted, Present, Absent, Size));
    }

    public static TheoryData<FileStorageState?, int, StorageFinding> UnreferencedCases()
    {
        // Offsets are minutes relative to now: future, recent, exactly at the age boundary, old.
        var data = new TheoryData<FileStorageState?, int, StorageFinding>();
        foreach (FileStorageState? state in new FileStorageState?[]
            { null, FileStorageState.Deleted, FileStorageState.Quarantine, FileStorageState.Clean })
        {
            bool live = state is FileStorageState.Quarantine or FileStorageState.Clean;
            StorageFinding actionable = state is null
                ? StorageFinding.OrphanedFile
                : StorageFinding.DeletedRecordFile;
            data.Add(state, 10, live ? StorageFinding.Consistent : StorageFinding.FutureTimestamp);
            data.Add(state, 5, live ? StorageFinding.Consistent : StorageFinding.RecentEntry);
            data.Add(state, -59, live ? StorageFinding.Consistent : StorageFinding.RecentEntry);
            data.Add(state, -60, live ? StorageFinding.Consistent : actionable);
            data.Add(state, -600, live ? StorageFinding.Consistent : actionable);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnreferencedCases))]
    public void DecideUnreferencedEntry_FollowsDecisionTable(
        FileStorageState? state,
        int offsetMinutes,
        StorageFinding finding)
    {
        Assert.Equal(
            finding,
            StorageReconciliationPolicy.DecideUnreferencedEntry(
                state,
                Now.AddMinutes(offsetMinutes),
                Now,
                MinimumAge));
    }

    [Theory]
    [InlineData(6, StorageFinding.FutureTimestamp)]
    [InlineData(5, StorageFinding.RecentEntry)]
    [InlineData(0, StorageFinding.RecentEntry)]
    [InlineData(-59, StorageFinding.RecentEntry)]
    [InlineData(-60, StorageFinding.ExpiredTempFile)]
    [InlineData(-6000, StorageFinding.ExpiredTempFile)]
    public void DecideTempEntry_UsesAgeAndFutureTolerance(int offsetMinutes, StorageFinding finding)
    {
        Assert.Equal(
            finding,
            StorageReconciliationPolicy.DecideTempEntry(Now.AddMinutes(offsetMinutes), Now, MinimumAge));
    }

    [Fact]
    public void IsOldEnough_TreatsExactCutoffAsOld()
    {
        Assert.True(StorageReconciliationPolicy.IsOldEnough(Now - MinimumAge, Now, MinimumAge));
        Assert.False(StorageReconciliationPolicy.IsOldEnough(
            Now - MinimumAge + TimeSpan.FromTicks(1),
            Now,
            MinimumAge));
    }

    [Fact]
    public void IsFutureTimestamp_AllowsFiveMinutesOfSkew()
    {
        Assert.False(StorageReconciliationPolicy.IsFutureTimestamp(Now.AddMinutes(5), Now));
        Assert.True(StorageReconciliationPolicy.IsFutureTimestamp(
            Now.AddMinutes(5) + TimeSpan.FromTicks(1),
            Now));
    }

    public static TheoryData<FileStorageState, StorageProbe, StorageProbe, long, StorageFinding> RetainedBytesCases => new()
    {
        // Quota is released only for bytes observed with the record size in the record's own
        // area, with any copy in the other area absent or an exact duplicate.
        { FileStorageState.Quarantine, Present, Absent, Size, StorageFinding.ExpiredFailedScan },
        { FileStorageState.Quarantine, Present, Present, Size, StorageFinding.ExpiredFailedScan },
        { FileStorageState.Clean, Absent, Present, Size, StorageFinding.ExpiredFailedScan },
        // An empty replacement area beside a matching duplicate must not release.
        { FileStorageState.Quarantine, Absent, Present, Size, StorageFinding.MisplacedCopy },
        { FileStorageState.Clean, Present, Absent, Size, StorageFinding.UnpromotedCopy },
        { FileStorageState.Quarantine, Absent, Absent, Size, StorageFinding.MissingBytes },
        { FileStorageState.Quarantine, WrongSize, Absent, Size, StorageFinding.SizeMismatch },
        { FileStorageState.Quarantine, Present, WrongSize, Size, StorageFinding.SizeMismatch },
        // A FIFO or device node reads as a zero-length file.
        { FileStorageState.Quarantine, Present, StorageProbe.Present(0, Now), Size, StorageFinding.SizeMismatch },
        { FileStorageState.Quarantine, StorageProbe.Present(0, Now), Absent, 0, StorageFinding.SizeMismatch },
        { FileStorageState.Quarantine, Unverifiable, Present, Size, StorageFinding.UnverifiableEntry },
        { FileStorageState.Quarantine, Present, Unverifiable, Size, StorageFinding.UnverifiableEntry },
        { FileStorageState.Quarantine, Unverifiable, Absent, Size, StorageFinding.UnverifiableEntry }
    };

    [Theory]
    [MemberData(nameof(RetainedBytesCases))]
    public void DecideRetainedBytes_ReleasesOnlyObservedBytes(
        FileStorageState state,
        StorageProbe quarantine,
        StorageProbe clean,
        long sizeBytes,
        StorageFinding expected)
    {
        Assert.Equal(
            expected,
            StorageReconciliationPolicy.DecideRetainedBytes(state, quarantine, clean, sizeBytes));
    }
}
