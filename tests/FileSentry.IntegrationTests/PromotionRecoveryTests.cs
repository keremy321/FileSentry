using System.Data.Common;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using static FileSentry.Api.Infrastructure.Storage.StoredFilePromotionStep;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Promotions that stop at every point, on one filesystem and on two real ones. An interruption is
// an exception that no code handles, so storage stays as a killed process would leave it, and the
// database transaction is rolled back. Recovery always runs in a new host, like after a restart.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class PromotionRecoveryTests : IAsyncLifetime
{
    // Several blocks, so a copy can stop in the middle.
    private const int Size = 300_000;
    private const int BlockSize = 128 * 1024;
    private const string SharedMemory = "/dev/shm";

    private static readonly TimeSpan BlockingLimit = TimeSpan.FromSeconds(30);

    private readonly AuthenticationApiFactory _factory;
    private readonly StorageMaintenanceTestContext _context;
    private readonly string _root;
    private readonly List<string> _directories = [];
    private byte[] _content = RandomNumberGenerator.GetBytes(Size);
    private readonly ManualTime _time = new();

    public PromotionRecoveryTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _context = new StorageMaintenanceTestContext(factory);
        _root = Path.Combine(factory.StorageRootPath, $"promotion-{Guid.NewGuid():N}");
        _directories.Add(_root);
        // Before the first host starts, because tests prepare files earlier.
        Directory.CreateDirectory(CleanRoot);
    }

    private string CleanRoot => Path.Combine(_root, "clean");

    private string QuarantineRoot => Path.Combine(_root, "quarantine");

    public Task InitializeAsync() => _context.ResetAsync();

    public async Task DisposeAsync()
    {
        foreach (string directory in _directories)
        {
            RestoreDirectoryMode(Path.Combine(directory, "quarantine"));
            Directory.Delete(directory, recursive: true);
        }

        await _context.ResetAsync();
    }

    public static TheoryData<StoredFilePromotionStep?, bool> Interruptions()
    {
        var data = new TheoryData<StoredFilePromotionStep?, bool>();
        foreach (bool twoFilesystems in new[] { false, true })
        {
            data.Add(null, twoFilesystems);
            foreach (StoredFilePromotionStep step in Enum.GetValues<StoredFilePromotionStep>())
            {
                data.Add(step, twoFilesystems);
            }
        }

        return data;
    }

    // ------------------------------------------------------------------ interruptions

    // Null stops before anything was written.
    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task InterruptedPromotion_IsNeverServed_AndBecomesCleanAfterARestart(
        StoredFilePromotionStep? interruptedAt,
        bool twoFilesystems)
    {
        if (!TryUseFilesystems(twoFilesystems))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using (WebApplicationFactory<Program> host = CreateHost())
        {
            if (interruptedAt is StoredFilePromotionStep step)
            {
                await Assert.ThrowsAsync<ProcessKilled>(() => PrepareAsync(host, InterruptAt(step)));
            }

            // What a killed process leaves, by the step it had reached.
            long[] temporary = interruptedAt switch
            {
                Copying => [BlockSize],
                Copied or Publishing or Published => [Size],
                _ => []
            };
            Assert.Equal(temporary, LengthOf(TemporaryPath(record)));
            Assert.Equal(
                interruptedAt is Published or RemovingOriginal or OriginalUnneeded or OriginalRemoved ? [Size] : [],
                LengthOf(CleanPath(record)));
            Assert.Equal(interruptedAt == OriginalRemoved ? [] : [Size], LengthOf(QuarantinePath(record)));
            await AssertUnfinishedAsync(host, record);
        }

        using WebApplicationFactory<Program> restarted = CreateHost();
        // The rest is found again by listing the areas. A complete copy is counted as well until
        // the record names it.
        Assert.Equal(
            interruptedAt switch
            {
                null or Starting => 0,
                Copying => BlockSize,
                // Two names of one file.
                Published => 2 * Size,
                _ => Size
            },
            await MeasureUnchargedAsync(restarted));

        Assert.Equal(1, await PrepareAsync(restarted));

        await AssertPromotedAsync(restarted, record);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromotionInterruptedAgainAndAgain_StillBecomesClean(bool twoFilesystems)
    {
        if (!TryUseFilesystems(twoFilesystems))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        foreach (StoredFilePromotionStep step in new[] { Copying, Copied, Copying, Published, RemovingOriginal })
        {
            await Assert.ThrowsAsync<ProcessKilled>(() => PrepareAsync(host, InterruptAt(step)));
            await AssertUnfinishedAsync(host, record);
        }

        using WebApplicationFactory<Program> restarted = CreateHost();
        Assert.Equal(1, await PrepareAsync(restarted));
        await AssertPromotedAsync(restarted, record);
    }

    [Theory]
    [InlineData(Copying, false)]
    [InlineData(Copied, false)]
    [InlineData(RemovingOriginal, true)]
    public async Task CancelledPromotion_LeavesNoIncompleteCopy_AndResumes(
        StoredFilePromotionStep cancelledAt,
        bool copyIsKept)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrepareAsync(
            host,
            step =>
            {
                if (step == cancelledAt)
                {
                    cancellation.Cancel();
                    // Later steps have nothing to wait for, so cancellation ends them only here.
                    if (copyIsKept)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                }
            },
            cancellation.Token));

        Assert.Empty(LengthOf(TemporaryPath(record)));
        Assert.Equal(copyIsKept ? [Size] : [], LengthOf(CleanPath(record)));
        await AssertUnfinishedAsync(host, record);
        Assert.Equal(0, Guard(host).ReservedBytes);

        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // ------------------------------------------------------------------ copies of older versions

    // Before temporary names existed, an interrupted copy had the final name.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(BlockSize, true)]
    [InlineData(Size - 1, true)]
    [InlineData(Size, true)]
    public async Task IncompleteOrCompleteCopyUnderTheFinalName_IsRecovered(int length, bool twoFilesystems)
    {
        if (!TryUseFilesystems(twoFilesystems))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content[..length]);
        using WebApplicationFactory<Program> host = CreateHost();
        await AssertUnfinishedAsync(host, record);

        Assert.Equal(1, await PrepareAsync(host));

        await AssertPromotedAsync(host, record);
    }

    public enum Difference
    {
        FirstByte,
        LastByte,
        ZerosAfterTheFirstBlock,
        ShorterWithADifferentLastByte,
        Longer
    }

    [Theory]
    [InlineData(Difference.FirstByte)]
    [InlineData(Difference.LastByte)]
    [InlineData(Difference.ZerosAfterTheFirstBlock)]
    [InlineData(Difference.ShorterWithADifferentLastByte)]
    [InlineData(Difference.Longer)]
    public async Task OtherContentInCleanStorage_IsNeitherAcceptedNorRemoved(Difference difference)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        byte[] other = [.. _content];
        switch (difference)
        {
            case Difference.FirstByte:
                other[0] ^= 1;
                break;
            case Difference.LastByte:
                other[^1] ^= 1;
                break;
            case Difference.ZerosAfterTheFirstBlock:
                other.AsSpan(BlockSize).Clear();
                break;
            case Difference.ShorterWithADifferentLastByte:
                other = other[..(Size / 2)];
                other[^1] ^= 1;
                break;
            case Difference.Longer:
                other = [.. other, 0];
                break;
        }

        File.WriteAllBytes(CleanPath(record), other);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(other, File.ReadAllBytes(CleanPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
    }

    // The original is only removed if it is a verified copy itself.
    [Fact]
    public async Task OtherContentInQuarantine_NextToACompleteCleanFile_IsKept()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        byte[] other = RandomNumberGenerator.GetBytes(Size);
        File.WriteAllBytes(QuarantinePath(record), other);
        File.WriteAllBytes(CleanPath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(other, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedOriginal_IsNotPromoted_AndTheOnlyCompleteCopyIsKept(bool underFinalName)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        byte[] damaged = [.. _content];
        damaged[^1] ^= 1;
        File.WriteAllBytes(QuarantinePath(record), damaged);
        byte[] leftover = underFinalName ? _content[..BlockSize] : _content;
        string leftoverPath = underFinalName ? CleanPath(record) : TemporaryPath(record);
        File.WriteAllBytes(leftoverPath, leftover);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(damaged, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(leftover, File.ReadAllBytes(leftoverPath));
    }

    // Another program linked the clean file, so its second name is not that of a promotion.
    [Fact]
    public async Task CleanFileWithAnotherLink_IsNotMistakenForAnInterruptedPromotion()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        CreateHardLink(CleanPath(record), Path.Combine(_root, "backup"));
        File.WriteAllBytes(TemporaryPath(record), _content);
        string before = DescribeStorage();
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(before, DescribeStorage());
    }

    [Fact]
    public async Task UnneededTemporaryCopy_NextToACompleteCleanFile_IsRemoved()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        File.WriteAllBytes(TemporaryPath(record), _content[..BlockSize]);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        await AssertPromotedAsync(host, record);
    }

    public enum TemporaryContent
    {
        // What a power loss can leave: complete length, but blocks that were never written.
        ZeroBlocks,

        // Not from a copy of this file.
        Other,
        OtherByteInAZeroBlock,
        Longer
    }

    private byte[] CreateTemporaryContent(TemporaryContent kind)
    {
        byte[] bytes = [.. _content];
        switch (kind)
        {
            case TemporaryContent.ZeroBlocks:
                bytes.AsSpan(4096, 4096).Clear();
                bytes.AsSpan(BlockSize).Clear();
                break;
            case TemporaryContent.Other:
                RandomNumberGenerator.Fill(bytes);
                break;
            case TemporaryContent.OtherByteInAZeroBlock:
                bytes.AsSpan(BlockSize).Clear();
                // Neither zero nor the byte of the original.
                bytes[^1] = (byte)(_content[^1] == 1 ? 2 : 1);
                break;
            case TemporaryContent.Longer:
                bytes = [.. bytes, 0];
                break;
        }

        return bytes;
    }

    [Theory]
    [InlineData(TemporaryContent.ZeroBlocks, true)]
    [InlineData(TemporaryContent.Other, false)]
    [InlineData(TemporaryContent.OtherByteInAZeroBlock, false)]
    [InlineData(TemporaryContent.Longer, false)]
    public async Task TemporaryFile_IsReplacedOnlyIfItCanBeAPartOfTheCopy(TemporaryContent kind, bool replaced)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        byte[] temporary = CreateTemporaryContent(kind);
        File.WriteAllBytes(TemporaryPath(record), temporary);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        if (replaced)
        {
            await AssertPromotedAsync(host, record);
            return;
        }

        await AssertFailedAsync(host, record);
        Assert.Equal(temporary, File.ReadAllBytes(TemporaryPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
    }

    [Fact]
    public async Task OtherContentUnderTheTemporaryName_NextToACompleteCleanFile_IsKept()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        byte[] other = CreateTemporaryContent(TemporaryContent.Other);
        File.WriteAllBytes(TemporaryPath(record), other);
        string before = DescribeStorage();
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        // The older copy is not trusted, and no new one can be made.
        await AssertFailedAsync(host, record);
        Assert.Equal(before, DescribeStorage());
    }

    // ------------------------------------------------------------------ replacing a complete copy

    public static TheoryData<StoredFilePromotionStep, bool> ReplacementInterruptions()
    {
        var data = new TheoryData<StoredFilePromotionStep, bool>();
        foreach (StoredFilePromotionStep step in Enum.GetValues<StoredFilePromotionStep>())
        {
            data.Add(step, false);
            data.Add(step, true);
        }

        return data;
    }

    // An earlier attempt left a complete copy next to the original. Whether it is on disk is not
    // known, so a new one replaces it, and a complete file has the final name all the time.
    [Theory]
    [MemberData(nameof(ReplacementInterruptions))]
    public async Task CompleteCopyOfAnEarlierAttempt_IsReplacedInOneStep_WhereverThatIsInterrupted(
        StoredFilePromotionStep interruptedAt,
        bool twoFilesystems)
    {
        if (!OperatingSystem.IsLinux() || !TryUseFilesystems(twoFilesystems))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        string earlier = await InodeAsync(CleanPath(record));
        void Observe(StoredFilePromotionStep step)
        {
            AssertComplete(CleanPath(record));
            if (step is RemovingOriginal or OriginalUnneeded)
            {
                AssertComplete(QuarantinePath(record));
                Assert.NotEqual(earlier, InodeAsync(CleanPath(record)).GetAwaiter().GetResult());
            }

            InterruptAt(interruptedAt)(step);
        }

        using (WebApplicationFactory<Program> host = CreateHost())
        {
            await Assert.ThrowsAsync<ProcessKilled>(() => PrepareAsync(host, Observe));

            Assert.Equal(
                interruptedAt switch
                {
                    Copying => [BlockSize],
                    Copied or Publishing => [Size],
                    _ => []
                },
                LengthOf(TemporaryPath(record)));
            Assert.Equal(interruptedAt == OriginalRemoved ? [] : [Size], LengthOf(QuarantinePath(record)));
            await AssertUnfinishedAsync(host, record);
        }

        using WebApplicationFactory<Program> restarted = CreateHost();
        Assert.Equal(1, await PrepareAsync(restarted));
        await AssertPromotedAsync(restarted, record);
    }

    // Another program changes an entry after it was compared, directly before the replacement.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntryReplacedDirectlyBeforeTheRename_IsKept_AndNothingIsLost(bool finalName)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        string changed = finalName ? CleanPath(record) : TemporaryPath(record);
        byte[] other = RandomNumberGenerator.GetBytes(Size);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            if (step == Publishing)
            {
                File.Delete(changed);
                File.WriteAllBytes(changed, other);
            }
        }));

        await AssertFailedAsync(host, record);
        Assert.Equal(other, File.ReadAllBytes(changed));
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        if (!finalName)
        {
            Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
        }
    }

    // Whether another file is on disk is not known, even if it has the same content.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedCopyReplacedByAnEqualFile_KeepsTheOriginal(bool earlierCopyExists)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        if (earlierCopyExists)
        {
            File.WriteAllBytes(CleanPath(record), _content);
        }

        string other = Path.Combine(_root, "other");
        File.WriteAllBytes(other, _content);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            if (step == Published)
            {
                File.Move(other, CleanPath(record), overwrite: true);
            }
        }));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
    }

    [Fact]
    public async Task ReplacementThatRunsOutOfSpace_Waits_AndKeepsBothCompleteFiles()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        string before = DescribeStorage();
        using WebApplicationFactory<Program> host = CreateHost();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(host, step =>
            {
                if (step == Copying)
                {
                    throw new IOException("Simulated full disk.", 28);
                }
            }));

            Assert.Equal(before, DescribeStorage());
            Assert.Equal(0, Guard(host).ReservedBytes);
            Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
            await AssertUnfinishedAsync(host, record);
            _time.Now += TimeSpan.FromHours(1);
        }

        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // ------------------------------------------------------------------ one directory for both areas

    // The file in clean storage is then the original itself, and removing it would lose the file.
    // The areas become one only after the start, because the API does not start with such storage. The gate
    // is bypassed, as if this happened directly after its check. See the next test for the gate itself.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AreasThatAreOneDirectory_KeepTheOnlyFile(bool cleanIsTheLink, bool afterAFailedFlush)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        using WebApplicationFactory<Program> host = CreateHost(out Func<ControlledStorageGate> gate);
        _ = host.Services;
        if (afterAFailedFlush)
        {
            File.WriteAllBytes(QuarantinePath(record), _content);
            Assert.Equal(0, await PrepareAsync(
                host,
                disk: new FlushProbe { Failing = PromotionFlush.Copy, Error = 5 }));
            File.Delete(QuarantinePath(record));
            _time.Now += TimeSpan.FromHours(1);
        }

        LinkAreas(cleanIsTheLink);
        gate().IsBypassed = true;
        File.WriteAllBytes(QuarantinePath(record), _content);
        string original = await InodeAsync(QuarantinePath(record));

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        // Not even a copy with the same content took its place.
        Assert.Equal(original, await InodeAsync(QuarantinePath(record)));
        Assert.Empty(LengthOf(TemporaryPath(record)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AreasThatBecomeOneDirectory_StopThePromotion_AndTheFileWaits(bool cleanIsTheLink)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        LinkAreas(cleanIsTheLink);
        File.WriteAllBytes(QuarantinePath(record), _content);
        string before = DescribeStorage();

        Assert.Equal(0, await PrepareAsync(host));

        Assert.Equal(before, DescribeStorage());
        await AssertUnfinishedAsync(host, record);
    }

    // Clean storage changes after its file was verified, which was the original itself or a real
    // copy. The original is then the last file that is known to be good.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanStorageReplacedAfterTheVerification_KeepsTheOriginal(bool oneDirectoryBefore)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        string replacement = Path.Combine(_root, "replacement");
        Directory.CreateDirectory(replacement);
        byte[] other = RandomNumberGenerator.GetBytes(Size);
        File.WriteAllBytes(Path.Combine(replacement, record.StorageName), other);
        using WebApplicationFactory<Program> host = CreateHost(out Func<ControlledStorageGate> gate);
        _ = host.Services;
        if (oneDirectoryBefore)
        {
            LinkAreas(cleanIsTheLink: true);
        }

        // As if everything happened directly after a check. The next test has the gate itself.
        gate().IsBypassed = true;

        File.WriteAllBytes(QuarantinePath(record), _content);

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            // With one directory the promotion stops before the original would be removed.
            if (step == (oneDirectoryBefore ? Publishing : RemovingOriginal))
            {
                Directory.Move(CleanRoot, Path.Combine(_root, "before"));
                Directory.Move(replacement, CleanRoot);
            }
        }));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(other, File.ReadAllBytes(CleanPath(record)));
    }

    [Fact]
    public async Task CleanStorageReplacedByOtherStorage_KeepsTheOriginal_AndTheFileWaits()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        string replacement = Path.Combine(_root, "replacement");
        Directory.CreateDirectory(replacement);
        byte[] other = RandomNumberGenerator.GetBytes(Size);
        File.WriteAllBytes(Path.Combine(replacement, record.StorageName), other);
        using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        File.WriteAllBytes(QuarantinePath(record), _content);

        Assert.Equal(0, await PrepareAsync(host, step =>
        {
            if (step == RemovingOriginal)
            {
                Directory.Move(CleanRoot, Path.Combine(_root, "before"));
                Directory.Move(replacement, CleanRoot);
            }
        }));

        await AssertUnfinishedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(other, File.ReadAllBytes(CleanPath(record)));

        Directory.Delete(CleanRoot, recursive: true);
        Directory.Move(Path.Combine(_root, "before"), CleanRoot);
        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AreasThatAreOneDirectory_PreventTheStart(bool cleanIsTheLink)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        LinkAreas(cleanIsTheLink);
        using WebApplicationFactory<Program> host = CreateHost();

        var exception = Assert.Throws<InvalidOperationException>(() => host.Services);

        Assert.Contains("same directory", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, exception.ToString(), StringComparison.Ordinal);
        Assert.Empty(ListNames(CleanRoot));
    }

    [Fact]
    public void SeparateAreas_AreEmptyAfterTheStart()
    {
        TryUseFilesystems(two: false);
        using WebApplicationFactory<Program> host = CreateHost();

        _ = host.Services;

        Assert.Equal(string.Empty, DescribeStorage());
    }

    // ------------------------------------------------------------------ several workers

    [Theory]
    [InlineData(Copying)]
    [InlineData(Copied)]
    [InlineData(RemovingOriginal)]
    public async Task SecondWorker_LeavesARunningPromotionAlone(StoredFilePromotionStep runningAt)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> first = CreateHost();
        using WebApplicationFactory<Program> second = CreateHost();
        using var pause = new Pause(runningAt);
        Task<int> running = Task.Run(() => PrepareAsync(first, pause.Observe));
        await pause.Reached.WaitAsync(BlockingLimit);
        string before = DescribeStorage();

        Assert.Equal(0, await PrepareAsync(second));
        StorageMaintenanceReport report = await _context.EnforceAsync(services: second.Services);

        Assert.Equal(before, DescribeStorage());
        Assert.Equal(0, Enum.GetValues<StorageFinding>().Sum(report.Detected));
        pause.Continue();
        Assert.Equal(1, await running.WaitAsync(BlockingLimit));
        await AssertPromotedAsync(first, record);
    }

    public static TheoryData<StoredFilePromotionStep?, bool> LostWorkers()
    {
        var data = new TheoryData<StoredFilePromotionStep?, bool>();
        foreach (bool earlierCopyExists in new[] { false, true })
        {
            data.Add(null, earlierCopyExists);
            foreach (StoredFilePromotionStep step in Enum.GetValues<StoredFilePromotionStep>())
            {
                data.Add(step, earlierCopyExists);
            }
        }

        return data;
    }

    // A worker that lost its database connection continues, while another one takes over and is
    // stopped at every step it reaches. The file lock on the original lets only one of them work.
    // Null means that the first worker has opened the original, but not locked it yet.
    [Theory]
    [MemberData(nameof(LostWorkers))]
    public async Task WorkerWithoutItsDatabaseLock_NeverPromotesTogetherWithTheNextOne(
        StoredFilePromotionStep? lostAt,
        bool earlierCopyExists)
    {
        // Other platforms take no file lock.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        using WebApplicationFactory<Program> lostHost = CreateHost();
        using WebApplicationFactory<Program> nextHost = CreateHost();
        foreach (StoredFilePromotionStep? nextAt in
            new StoredFilePromotionStep?[] { null }.Concat(
                Enum.GetValues<StoredFilePromotionStep>().Cast<StoredFilePromotionStep?>()))
        {
            FileRecord record = await InsertScannedCleanAsync();
            File.WriteAllBytes(QuarantinePath(record), _content);
            if (earlierCopyExists)
            {
                File.WriteAllBytes(CleanPath(record), _content);
            }

            void AssertNothingIsLost() =>
                Assert.True(IsComplete(QuarantinePath(record)) || IsComplete(CleanPath(record)));
            using var lostPause = new Pause(lostAt ?? Starting);
            using var nextPause = new Pause(nextAt ?? Starting);
            var nextSteps = new List<StoredFilePromotionStep>();
            Task<int> lost = Task.Run(() => PrepareAsync(
                lostHost,
                step =>
                {
                    AssertNothingIsLost();
                    if (lostAt is not null)
                    {
                        lostPause.Observe(step);
                    }

                    AssertNothingIsLost();
                },
                disk: new FlushProbe
                {
                    OnLock = () =>
                    {
                        if (lostAt is null)
                        {
                            lostPause.Observe(Starting);
                        }
                    }
                }));
            await lostPause.Reached.WaitAsync(BlockingLimit);
            await TerminateTransactionsAsync();

            Task<int> next = Task.Run(() => PrepareAsync(nextHost, step =>
            {
                nextSteps.Add(step);
                AssertNothingIsLost();
                if (nextAt is not null)
                {
                    nextPause.Observe(step);
                }

                AssertNothingIsLost();
            }));
            await Task.WhenAny(next, nextPause.Reached).WaitAsync(BlockingLimit);
            if (lostAt is not null)
            {
                // It waits as long as the original can still be needed or removed. After that it
                // finds only the clean file.
                Assert.Equal(lostAt == OriginalRemoved ? 1 : 0, await next);
                Assert.Empty(nextSteps);
            }

            AssertNothingIsLost();
            lostPause.Continue();
            // Its transaction is gone, so it can store no result.
            await AssertLostItsTransactionAsync(lost);
            AssertNothingIsLost();

            nextPause.Continue();
            if (await next.WaitAsync(BlockingLimit) == 0)
            {
                await AssertUnfinishedAsync(nextHost, record);
                Assert.False(await TryClaimAsync(nextHost));
                _time.Now += TimeSpan.FromHours(1);
                Assert.Equal(1, await PrepareAsync(nextHost));
            }

            await AssertPromotedAsync(nextHost, record);
            Assert.Equal(0, Guard(lostHost).ReservedBytes);
            File.Delete(CleanPath(record));
        }
    }

    [Theory]
    [InlineData(PromotionFlush.Copy)]
    [InlineData(PromotionFlush.VerifiedFile)]
    [InlineData(PromotionFlush.CleanArea)]
    public async Task WorkerWithoutItsDatabaseLock_ThatCannotFlush_KeepsTheOriginalForTheNextOne(
        PromotionFlush failing)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        using WebApplicationFactory<Program> lostHost = CreateHost();
        using WebApplicationFactory<Program> nextHost = CreateHost();
        using var lostPause = new Pause(Starting);
        Task<int> lost = Task.Run(() => PrepareAsync(
            lostHost,
            lostPause.Observe,
            disk: new FlushProbe { Failing = failing }));
        await lostPause.Reached.WaitAsync(BlockingLimit);
        await TerminateTransactionsAsync();
        Assert.Equal(0, await PrepareAsync(nextHost));

        lostPause.Continue();
        await AssertLostItsTransactionAsync(lost);

        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        AssertComplete(CleanPath(record));
        string unflushed = await InodeAsync(CleanPath(record));
        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(nextHost, step =>
        {
            if (step == RemovingOriginal)
            {
                Assert.NotEqual(unflushed, InodeAsync(CleanPath(record)).GetAwaiter().GetResult());
            }
        }));
        await AssertPromotedAsync(nextHost, record);
    }

    // ------------------------------------------------------------------ the file lock of the original

    // A real process holds the lock, as a second API process would, and is killed.
    [Fact]
    public async Task OriginalLockedByAnotherProcess_WaitsUntilThatIsKilled()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        // What it had copied so far.
        File.WriteAllBytes(TemporaryPath(record), _content[..BlockSize]);
        string before = DescribeStorage();
        using WebApplicationFactory<Program> host = CreateHost();
        // Becomes "echo" and "cat" with the lock, which stay until they are killed.
        using Process holder = Process.Start(new ProcessStartInfo(
            "flock",
            ["--no-fork", "--exclusive", QuarantinePath(record), "sh", "-c", "echo locked; exec cat"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            Assert.Equal("locked", await holder.StandardOutput.ReadLineAsync().WaitAsync(BlockingLimit));
            // More often than a scan is retried.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                Assert.Equal(0, await PrepareAsync(host));
                Assert.Equal(before, DescribeStorage());
                await AssertUnfinishedAsync(host, record);
                _time.Now += TimeSpan.FromHours(1);
            }
        }
        finally
        {
            holder.Kill();
            await holder.WaitForExitAsync().WaitAsync(BlockingLimit);
        }

        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // As the upload does for a moment if quarantine has no unnamed files, or retention while it
    // hashes a file.
    [Fact]
    public async Task OriginalOpenedElsewhereWithASharedLock_OnlyDelaysThePromotion()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        using (new FileStream(QuarantinePath(record), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(0, await PrepareAsync(host));
            await AssertUnfinishedAsync(host, record);
        }

        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // ENOLCK, EOPNOTSUPP, and ENOSYS: nothing is promoted without the lock, and nothing is lost.
    [Theory]
    [InlineData(37)]
    [InlineData(95)]
    [InlineData(38)]
    public async Task StorageWithoutWorkingFileLocks_KeepsTheFileWaiting(int error)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        string before = DescribeStorage();
        using WebApplicationFactory<Program> host = CreateHost();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(
                host,
                _ => Assert.Fail("Nothing may be promoted."),
                disk: new FlushProbe { LockError = error }));
            Assert.Equal(before, DescribeStorage());
            await AssertUnfinishedAsync(host, record);
            _time.Now += TimeSpan.FromHours(1);
        }

        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // The file that was opened loses its name before it is locked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalWithoutItsName_IsNotUsed(bool replaced)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(CleanPath(record), _content);
        string clean = await InodeAsync(CleanPath(record));
        byte[] other = RandomNumberGenerator.GetBytes(Size);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(
            host,
            _ => Assert.Fail("Nothing may be copied."),
            disk: new FlushProbe
            {
                OnLock = () =>
                {
                    File.Delete(QuarantinePath(record));
                    if (replaced)
                    {
                        File.WriteAllBytes(QuarantinePath(record), other);
                    }
                }
            }));

        Assert.Equal(clean, await InodeAsync(CleanPath(record)));
        if (replaced)
        {
            await AssertFailedAsync(host, record);
            Assert.Equal(other, File.ReadAllBytes(QuarantinePath(record)));
            return;
        }

        // Only the clean file is left, as after an attempt that stopped before its commit.
        await AssertPromotedAsync(host, record);
    }

    // ------------------------------------------------------------------ deletion meanwhile

    // The owner can delete the file as soon as the lock is gone.
    [Theory]
    [InlineData(Copying, false)]
    [InlineData(Copied, false)]
    [InlineData(Published, false)]
    [InlineData(RemovingOriginal, false)]
    [InlineData(Copying, true)]
    [InlineData(Copied, true)]
    [InlineData(Publishing, true)]
    [InlineData(Published, true)]
    public async Task WorkerWithoutItsLock_CannotBringADeletedFileBack(
        StoredFilePromotionStep lostAt,
        bool earlierCopyExists)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        if (earlierCopyExists)
        {
            File.WriteAllBytes(CleanPath(record), _content);
        }

        using WebApplicationFactory<Program> host = CreateHost();
        using var pause = new Pause(lostAt);
        Task<int> lost = Task.Run(() => PrepareAsync(host, pause.Observe));
        await pause.Reached.WaitAsync(BlockingLimit);
        await TerminateTransactionsAsync();
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", record.OwnerId);
        pause.Continue();
        await AssertLostItsTransactionAsync(lost);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(string.Empty, DescribeStorage());
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(record.Id))!.Status);
    }

    // ------------------------------------------------------------------ failed flushes

    public enum Meanwhile
    {
        // The disk of the database often fails together with that of the files.
        CommitFails,
        ConnectionIsLost,
        HostStops
    }

    // Unless the host only stops, nothing then says that the copy could not be flushed, and a second
    // flush of it would succeed.
    [Theory]
    [InlineData(PromotionFlush.VerifiedFile, Meanwhile.CommitFails)]
    [InlineData(PromotionFlush.CleanArea, Meanwhile.CommitFails)]
    [InlineData(PromotionFlush.VerifiedFile, Meanwhile.ConnectionIsLost)]
    [InlineData(PromotionFlush.CleanArea, Meanwhile.ConnectionIsLost)]
    [InlineData(PromotionFlush.VerifiedFile, Meanwhile.HostStops)]
    [InlineData(PromotionFlush.CleanArea, Meanwhile.HostStops)]
    public async Task FailedFlush_LeadsToANewCopy_EvenIfItCouldNotBeRecorded(
        PromotionFlush failing,
        Meanwhile meanwhile)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using var stopping = new CancellationTokenSource();
        var disk = new FlushProbe
        {
            Failing = failing,
            Error = 5,
            OnFailure = meanwhile switch
            {
                Meanwhile.ConnectionIsLost => () => TerminateTransactionsAsync().GetAwaiter().GetResult(),
                Meanwhile.HostStops => stopping.Cancel,
                _ => () => { }
            }
        };
        var commits = new CommitFailure(() => meanwhile == Meanwhile.CommitFails && disk.Failures > 0);
        using (WebApplicationFactory<Program> host = CreateHost(commits))
        {
            Task<int> attempt = PrepareAsync(host, cancellationToken: stopping.Token, disk: disk);
            switch (meanwhile)
            {
                case Meanwhile.CommitFails:
                    await Assert.ThrowsAsync<ProcessKilled>(() => attempt);
                    break;
                case Meanwhile.ConnectionIsLost:
                    await AssertLostItsTransactionAsync(attempt);
                    break;
                default:
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
                    break;
            }

            await AssertUnfinishedAsync(host, record);
        }

        Assert.Equal(1, disk.Failures);
        Assert.Equal(meanwhile == Meanwhile.CommitFails, commits.Reached);
        Assert.Equal(
            meanwhile == Meanwhile.HostStops ? ScanFailureCode.StorageError : null,
            (await LoadAttemptAsync(record)).FailureCode);
        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
        string unflushed = await InodeAsync(CleanPath(record));
        disk.Failing = null;
        bool compared = false;

        using WebApplicationFactory<Program> restarted = CreateHost();
        Assert.Equal(1, await PrepareAsync(
            restarted,
            step =>
            {
                if (step == RemovingOriginal)
                {
                    compared = true;
                    AssertComplete(QuarantinePath(record));
                    Assert.NotEqual(unflushed, InodeAsync(CleanPath(record)).GetAwaiter().GetResult());
                }
            },
            disk: disk));

        Assert.True(compared);
        // The new copy was flushed before it got the name.
        Assert.Equal(
            [PromotionFlush.Copy, PromotionFlush.VerifiedFile, PromotionFlush.CleanArea, PromotionFlush.QuarantineArea],
            disk.Flushed.TakeLast(4));
        await AssertPromotedAsync(restarted, record);
    }

    public static TheoryData<PromotionFlush, int, bool> FailedFlushes()
    {
        var data = new TheoryData<PromotionFlush, int, bool>();
        foreach (PromotionFlush flush in new[] { PromotionFlush.Copy, PromotionFlush.VerifiedFile, PromotionFlush.CleanArea })
        {
            // EIO, EROFS, ENOSPC, and EINVAL from the kernel.
            foreach (int error in new[] { 5, 30, 28, FlushProbe.Einval })
            {
                data.Add(flush, error, false);
            }

            data.Add(flush, 5, true);
        }

        return data;
    }

    // As long as the flush fails, the file waits with its clean result: it is not Clean, not
    // scanned again, and never ScanFailed. Each attempt flushes a new copy, because a second flush
    // of the same one could succeed although its data is lost.
    [Theory]
    [MemberData(nameof(FailedFlushes))]
    public async Task FailedFlush_KeepsTheOriginal_AndIsRetriedWithANewCopy_WithoutAScan(
        PromotionFlush failing,
        int error,
        bool twoFilesystems)
    {
        if (!OperatingSystem.IsLinux() || !TryUseFilesystems(twoFilesystems))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        var disk = new FlushProbe { Failing = failing, Error = error };
        int copies = 0;
        void CountCopies(StoredFilePromotionStep step) => copies += step == Starting ? 1 : 0;

        // More often than a scan is retried.
        const int attempts = 6;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(host, CountCopies, disk: disk));

            Assert.Equal(attempt, copies);
            Assert.Equal(attempt, disk.Failures);
            // Nothing is flushed after the failure.
            Assert.Equal(failing, disk.Flushed.Last());
            Assert.Equal(attempt * (int)failing, disk.Flushed.Count);
            Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
            Assert.Empty(LengthOf(TemporaryPath(record)));
            Assert.Equal(failing == PromotionFlush.Copy ? [] : [Size], LengthOf(CleanPath(record)));
            // The second copy is counted once, however often it is replaced.
            Assert.Equal(failing == PromotionFlush.Copy ? 0 : Size, Guard(host).Uncharged.CurrentBytes);
            Assert.Equal(0, Guard(host).ReservedBytes);
            await AssertUnfinishedAsync(host, record);

            // Neither tried again before it is due, nor offered to the scanner.
            Assert.Equal(0, await PrepareAsync(host, CountCopies, disk: disk));
            Assert.Equal(attempt, copies);
            Assert.False(await TryClaimAsync(host));
            _time.Now += TimeSpan.FromHours(1);
            Assert.False(await TryClaimAsync(host));
        }

        disk.Failing = null;
        using WebApplicationFactory<Program> restarted = CreateHost();
        Assert.Equal(1, await PrepareAsync(restarted, CountCopies, disk: disk));

        Assert.Equal(attempts + 1, copies);
        await AssertPromotedAsync(restarted, record);
        Assert.Null((await LoadAttemptAsync(record)).FailureCode);
    }

    [Fact]
    public async Task UnflushedCopyThatCannotBeRemoved_IsNotFlushedAgain()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        var disk = new FlushProbe { Failing = PromotionFlush.CleanArea, Error = 5 };
        Assert.Equal(0, await PrepareAsync(host, disk: disk));
        Assert.Equal(1, disk.Failures);

        // From here on every flush would succeed.
        disk.Failing = null;
        int flushes = disk.Flushed.Count;
        SetDirectoryMode(CleanRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                _time.Now += TimeSpan.FromHours(1);
                Assert.Equal(0, await PrepareAsync(host, disk: disk));
                await AssertUnfinishedAsync(host, record);
            }
        }
        finally
        {
            RestoreDirectoryMode(CleanRoot);
        }

        Assert.Equal(flushes, disk.Flushed.Count);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);

        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host, disk: disk));
        await AssertPromotedAsync(host, record);
    }

    // As when the filesystem becomes read-only: neither the failed copy can be removed nor a new one
    // created.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanStorageThatCannotBeChangedAfterAFailedFlush_CausesNoScan(bool copyRemains)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        void Protect() => SetDirectoryMode(CleanRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var disk = new FlushProbe
        {
            Failing = PromotionFlush.Copy,
            Error = 30,
            OnFailure = copyRemains ? Protect : () => { }
        };
        try
        {
            Assert.Equal(0, await PrepareAsync(host, disk: disk));
            Protect();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                _time.Now += TimeSpan.FromHours(1);
                Assert.Equal(0, await PrepareAsync(host, disk: disk));
                await AssertUnfinishedAsync(host, record);
                Assert.False(await TryClaimAsync(host));
            }
        }
        finally
        {
            RestoreDirectoryMode(CleanRoot);
        }

        Assert.Equal(1, disk.Failures);
        Assert.Equal(copyRemains ? [Size] : [], LengthOf(TemporaryPath(record)));
        Assert.Equal(copyRemains ? Size : 0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));

        disk.Failing = null;
        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host, disk: disk));
        await AssertPromotedAsync(host, record);
    }

    // Whatever has the final name by the next attempt is only removed if the original still has the
    // same content and is another file.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedFlush_NeverLeadsToTheRemovalOfTheOnlyCompleteFile(bool originalIsDamaged)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        var disk = new FlushProbe { Failing = PromotionFlush.CleanArea, Error = 5 };
        Assert.Equal(0, await PrepareAsync(host, disk: disk));

        byte[] damaged = [.. _content];
        damaged[^1] ^= 1;
        File.WriteAllBytes(originalIsDamaged ? QuarantinePath(record) : CleanPath(record), damaged);
        _time.Now += TimeSpan.FromHours(1);
        disk.Failing = null;
        Assert.Equal(1, await PrepareAsync(host, disk: disk));

        await AssertFailedAsync(host, record);
        Assert.Equal(originalIsDamaged ? damaged : _content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(originalIsDamaged ? _content : damaged, File.ReadAllBytes(CleanPath(record)));
    }

    // The clean file and its name are on disk by then. At worst the original comes back after a
    // power loss, next to the clean file.
    [Fact]
    public async Task FailedFlushAfterTheOriginalWasRemoved_DoesNotFailThePromotion()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        var disk = new FlushProbe { Failing = PromotionFlush.QuarantineArea, Error = 5 };

        Assert.Equal(1, await PrepareAsync(host, disk: disk));

        Assert.Equal(OperatingSystem.IsLinux() ? 1 : 0, disk.Failures);
        await AssertPromotedAsync(host, record);
    }

    // ------------------------------------------------------------------ storage that cannot be used

    public static TheoryData<int, StoredFilePromotionStep> StorageErrorCodes()
    {
        var data = new TheoryData<int, StoredFilePromotionStep>();
        // EPERM, EIO, EACCES, ENOSPC, EROFS, and EDQUOT.
        foreach (int error in new[] { 1, 5, 13, 28, 30, 122 })
        {
            foreach (StoredFilePromotionStep step in new[] { Starting, Copying, Publishing, RemovingOriginal })
            {
                data.Add(error, step);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StorageErrorCodes))]
    public async Task ErrorOfAllOfStorage_KeepsTheFileWaiting_WithoutAScan(int error, StoredFilePromotionStep failingAt)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        // More often than a scan is retried.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(host, FailAt(failingAt, error)));

            await AssertUnfinishedAsync(host, record);
            Assert.False(await TryClaimAsync(host));
            Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
            Assert.Empty(LengthOf(TemporaryPath(record)));
            Assert.Equal(0, Guard(host).ReservedBytes);
            Assert.Equal(failingAt == RemovingOriginal ? Size : 0, Guard(host).Uncharged.CurrentBytes);
            _time.Now += TimeSpan.FromHours(1);
        }

        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    // With a failing disk each try can take seconds, and new files are scanned only between batches.
    [Fact]
    public async Task ErrorOfAllOfStorage_EndsTheBatchEarly_AndEveryFileGetsItsTurn()
    {
        TryUseFilesystems(two: false);
        for (int index = 0; index < 8; index++)
        {
            File.WriteAllBytes(QuarantinePath(await InsertScannedCleanAsync()), _content);
        }

        using WebApplicationFactory<Program> host = CreateHost();
        int tried = 0;
        StoredFilePromotionObserver failing = step =>
        {
            if (step == Copying)
            {
                tried++;
                throw new IOException("Simulated storage error.", 5);
            }
        };

        Assert.Equal(0, await PrepareAsync(host, failing));
        Assert.Equal(5, tried);
        Assert.Equal(0, await PrepareAsync(host, failing));
        Assert.Equal(8, tried);

        // All of them wait now, so the next poll does nothing.
        Assert.Equal(0, await PrepareAsync(host, failing));
        Assert.Equal(8, tried);

        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(8, await PrepareAsync(host));
    }

    // EINTR, EAGAIN, EBUSY, EINVAL, EMFILE, EOPNOTSUPP, and EUCLEAN. Having waited for another error
    // before makes no difference.
    [Theory]
    [InlineData(4)]
    [InlineData(11)]
    [InlineData(16)]
    [InlineData(22)]
    [InlineData(24)]
    [InlineData(95)]
    [InlineData(117)]
    public async Task OtherErrorCode_FailsThePromotion_AlsoAfterAStorageError(int error)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        Assert.Equal(0, await PrepareAsync(host, FailAt(Copying, 30)));
        _time.Now += TimeSpan.FromHours(1);

        Assert.Equal(1, await PrepareAsync(host, FailAt(Copying, error)));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
    }

    // Waiting would never end, so the owner gets a final status. EPERM alone would wait.
    [Fact]
    public async Task CleanStorageWithoutHardLinks_FailsThePromotion()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            if (step == Publishing)
            {
                throw new HardLinksNotSupportedException(1);
            }
        }));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
    }

    // Waiting is no verification: what is in quarantine afterwards is checked like the first time.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalChangedWhileItsPromotionWaited_IsNotPromoted(bool removed)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        SetDirectoryMode(CleanRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(0, await PrepareAsync(host));
        }
        finally
        {
            RestoreDirectoryMode(CleanRoot);
        }

        byte[] damaged = [.. _content];
        damaged[^1] ^= 1;
        File.Delete(QuarantinePath(record));
        if (!removed)
        {
            File.WriteAllBytes(QuarantinePath(record), damaged);
        }

        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record, removed ? ScanFailureCode.FileMissing : ScanFailureCode.StorageError);
        Assert.Empty(ListNames(CleanRoot));
    }

    // ------------------------------------------------------------------ original and permissions

    [Fact]
    public async Task OriginalThatCannotBeRemoved_DefersThePromotion_WithoutAScanFailure()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        SetDirectoryMode(QuarantineRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(host));
            await AssertUnfinishedAsync(host, record);
            Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);
            _time.Now += TimeSpan.FromHours(1);
        }

        RestoreDirectoryMode(QuarantineRoot);
        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    [Fact]
    public async Task CopyThatCannotBeRemoved_IsCountedAsUsedSpace()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        try
        {
            // The copy can then neither get its final name nor be removed.
            Assert.Equal(0, await PrepareAsync(host, step =>
            {
                if (step == Copied)
                {
                    SetDirectoryMode(CleanRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }
            }));
        }
        finally
        {
            RestoreDirectoryMode(CleanRoot);
        }

        await AssertUnfinishedAsync(host, record);
        Assert.Equal([Size], LengthOf(TemporaryPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);

        _time.Now += TimeSpan.FromHours(1);
        Assert.Equal(1, await PrepareAsync(host));
        await AssertPromotedAsync(host, record);
    }

    [Fact]
    public async Task RemovalOfTheOriginalThatCannotBeFlushed_DoesNotFailThePromotion()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        try
        {
            // Files can still be removed from this directory, but it cannot be opened.
            Assert.Equal(1, await PrepareAsync(host, step =>
            {
                if (step == RemovingOriginal)
                {
                    SetDirectoryMode(QuarantineRoot, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }));
        }
        finally
        {
            RestoreDirectoryMode(QuarantineRoot);
        }

        await AssertPromotedAsync(host, record);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.UserRead)]
    public async Task PromotedFile_KeepsThePermissionsOfTheOriginal(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.SetUnixFileMode(QuarantinePath(record), mode);
        using WebApplicationFactory<Program> host = CreateHost();
        UnixFileMode? whileCopying = null;

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            if (step == Copying && !OperatingSystem.IsWindows())
            {
                whileCopying = File.GetUnixFileMode(TemporaryPath(record));
            }
        }));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, whileCopying);
        Assert.Equal(mode, File.GetUnixFileMode(CleanPath(record)));
        await AssertPromotedAsync(host, record);
    }

    // ------------------------------------------------------------------ deletion

    [Theory]
    [InlineData(Copying)]
    [InlineData(Copied)]
    [InlineData(Published)]
    [InlineData(RemovingOriginal)]
    public async Task OwnerDelete_RemovesEveryCopyOfAnInterruptedPromotion(StoredFilePromotionStep interruptedAt)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        await Assert.ThrowsAsync<ProcessKilled>(() => PrepareAsync(host, InterruptAt(interruptedAt)));
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", record.OwnerId);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(string.Empty, DescribeStorage());
        Assert.Equal(0, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal(0, await PrepareAsync(host));
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(record.Id))!.Status);
    }

    // Its scan had finished in an older version, which accepted other documents too. The upgrade came before its release,
    // for example because the disk was full.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task WaitingRelease_HappensOnlyIfTheDocumentWouldBeAcceptedNow(bool isPrepared, bool isOriginalRemoved)
    {
        TryUseFilesystems(two: false);
        _content = CreateDocument();
        _content[8] = isPrepared ? (byte)14 : _content[8];
        FileRecord record = await InsertScannedCleanAsync();
        string path = isOriginalRemoved ? CleanPath(record) : QuarantinePath(record);
        File.WriteAllBytes(path, _content);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        if (!isPrepared)
        {
            await AssertPromotedAsync(host, record);
            return;
        }

        await AssertFailedAsync(host, record, ScanFailureCode.ScannerSizeLimit);
        Assert.Null((await _context.LoadRecordAsync(record.Id))!.NextScanAttemptAtUtc);
        Assert.Equal([path], StoredFiles(QuarantineRoot).Concat(StoredFiles(CleanRoot)));
        Assert.Equal(_content, File.ReadAllBytes(path));
    }

    // While a copy has its temporary name, a worker without its lock can still give it the final
    // one. So the final name must be removed last. The temporary name is made undeletable here.
    [Fact]
    public async Task OwnerDelete_RemovesTheFinalNameLast()
    {
        TryUseFilesystems(two: false);
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(), FileRecordStatus.Clean, FileStorageState.Clean, Size);
        await _context.InsertAsync(record);
        File.WriteAllBytes(CleanPath(record), _content);
        Directory.CreateDirectory(TemporaryPath(record));
        using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", record.OwnerId);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
    }

    [Fact]
    public async Task InfectedFile_IsRemovedTogetherWithAnInterruptedCopy()
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Infected);
        File.WriteAllBytes(QuarantinePath(record), _content);
        File.WriteAllBytes(TemporaryPath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        FileRecord infected = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Infected, infected.Status);
        Assert.Equal(FileStorageState.Deleted, infected.StorageState);
        Assert.Equal(string.Empty, DescribeStorage());
    }

    // ------------------------------------------------------------------ storage maintenance

    public enum LeftoverOwner
    {
        // The record's bytes are complete in the area its state names.
        Clean,
        Quarantined,

        // The record's own bytes are missing, or not the recorded ones.
        Missing,
        Damaged,
        Deleted,
        NoRecord
    }

    [Theory]
    [InlineData(LeftoverOwner.Clean, StorageFinding.InterruptedPromotion, true)]
    [InlineData(LeftoverOwner.Quarantined, StorageFinding.InterruptedPromotion, true)]
    [InlineData(LeftoverOwner.Missing, StorageFinding.InterruptedPromotion, false)]
    [InlineData(LeftoverOwner.Damaged, StorageFinding.InterruptedPromotion, false)]
    [InlineData(LeftoverOwner.Deleted, StorageFinding.DeletedRecordFile, true)]
    [InlineData(LeftoverOwner.NoRecord, StorageFinding.OrphanedFile, true)]
    public async Task Maintenance_ReportsAnOldLeftover_AndRemovesItOnlyIfItIsNotNeeded(
        LeftoverOwner owner,
        StorageFinding expected,
        bool removed)
    {
        TryUseFilesystems(two: false);
        bool deleted = owner == LeftoverOwner.Deleted;
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            deleted ? FileRecordStatus.Deleted : owner == LeftoverOwner.Quarantined
                ? FileRecordStatus.ScanFailed
                : FileRecordStatus.Clean,
            deleted ? FileStorageState.Deleted : owner == LeftoverOwner.Quarantined
                ? FileStorageState.Quarantine
                : FileStorageState.Clean,
            Size);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(_content)).ToLowerInvariant();
        if (owner != LeftoverOwner.NoRecord)
        {
            await _context.InsertAsync(record);
        }

        byte[] own = [.. _content];
        own[0] ^= (byte)(owner == LeftoverOwner.Damaged ? 1 : 0);
        if (owner is LeftoverOwner.Clean or LeftoverOwner.Damaged)
        {
            File.WriteAllBytes(CleanPath(record), own);
        }
        else if (owner == LeftoverOwner.Quarantined)
        {
            File.WriteAllBytes(QuarantinePath(record), own);
        }

        long charged = await _context.GetChargedBytesAsync(record.OwnerId);
        File.WriteAllBytes(TemporaryPath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        // Recent leftovers of retained records are normal; those of nobody are only reported.
        StorageMaintenanceReport recent = await _context.EnforceAsync(services: host.Services);
        Assert.Equal(
            owner is LeftoverOwner.Deleted or LeftoverOwner.NoRecord ? 1 : 0,
            recent.Detected(StorageFinding.RecentEntry));
        Assert.Equal(0, recent.TotalResolved);

        SetAge(TemporaryPath(record), Old);
        string before = DescribeStorage();
        StorageMaintenanceReport reportOnly = await _context.ReportAsync(services: host.Services);
        Assert.Equal(1, reportOnly.Detected(expected));
        Assert.Equal(0, reportOnly.Detected(StorageFinding.UnexpectedEntry));
        Assert.Equal(0, reportOnly.TotalResolved);
        Assert.Equal(before, DescribeStorage());

        StorageMaintenanceReport enforce = await _context.EnforceAsync(services: host.Services);

        Assert.Equal(1, enforce.Detected(expected));
        Assert.Equal(removed ? 1 : 0, enforce.Resolved(expected));
        Assert.Equal(removed ? 1 : 0, enforce.TotalResolved);
        Assert.Equal(!removed, File.Exists(TemporaryPath(record)));
        Assert.Equal(charged, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal(
            removed ? 1 : 0,
            (await _context.LoadAuditsAsync(record.Id))
                .Count(audit => audit.EventType == AuditEventType.OrphanedStorageRemoved));
        if (owner is LeftoverOwner.Clean or LeftoverOwner.Quarantined)
        {
            string ownPath = owner == LeftoverOwner.Clean ? CleanPath(record) : QuarantinePath(record);
            Assert.Equal(_content, File.ReadAllBytes(ownPath));
        }

        AssertNoPathsLogged();
    }

    [Fact]
    public async Task Maintenance_KeepsOtherContentUnderTheTemporaryName()
    {
        TryUseFilesystems(two: false);
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(), FileRecordStatus.Clean, FileStorageState.Clean, Size);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(_content)).ToLowerInvariant();
        await _context.InsertAsync(record);
        File.WriteAllBytes(CleanPath(record), _content);
        byte[] other = CreateTemporaryContent(TemporaryContent.Other);
        File.WriteAllBytes(TemporaryPath(record), other);
        SetAge(TemporaryPath(record), Old);
        using WebApplicationFactory<Program> host = CreateHost();

        StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);

        Assert.Equal(1, report.Detected(StorageFinding.ContentMismatch));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(other, File.ReadAllBytes(TemporaryPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
    }

    // Otherwise the charge would be gone while the bytes are still stored.
    [Fact]
    public async Task FailedScanRetention_WaitsWhileATemporaryCopyExists()
    {
        TryUseFilesystems(two: false);
        DateTimeOffset expired = DateTimeOffset.UtcNow.AddDays(-2);
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.ScanFailed,
            FileStorageState.Quarantine,
            Size,
            expired);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(_content)).ToLowerInvariant();
        record.ScanCompletedAtUtc = expired;
        record.LastScanFailureCode = ScanFailureCode.StorageError;
        await _context.InsertAsync(record);
        File.WriteAllBytes(QuarantinePath(record), _content);
        // Too recent for the pass that removes such copies.
        File.WriteAllBytes(TemporaryPath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();

        StorageMaintenanceReport waiting = await _context.EnforceAsync(
            options => options.ScanFailedRetentionDays = 1,
            host.Services);

        Assert.Equal(0, waiting.TotalResolved);
        Assert.Equal(1, waiting.Detected(StorageFinding.InterruptedPromotion));
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal([Size], LengthOf(QuarantinePath(record)));

        SetAge(TemporaryPath(record), Old);
        StorageMaintenanceReport released = await _context.EnforceAsync(
            options => options.ScanFailedRetentionDays = 1,
            host.Services);

        Assert.Equal(1, released.Resolved(StorageFinding.InterruptedPromotion));
        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(0, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal(string.Empty, DescribeStorage());
    }

    [Theory]
    [InlineData(true, StorageFinding.RecordBusy)]
    [InlineData(false, StorageFinding.InFlightEntry)]
    public async Task Maintenance_NeverRemovesACopyInProgress_HoweverOldItLooks(
        bool holdsRowLock,
        StorageFinding expected)
    {
        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        using var pause = new Pause(Copying);
        Task<int> running = Task.Run(() => PrepareAsync(host, pause.Observe));
        await pause.Reached.WaitAsync(BlockingLimit);
        if (!holdsRowLock)
        {
            await TerminateTransactionsAsync();
        }

        SetAge(TemporaryPath(record), Old);
        StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);

        Assert.Equal(1, report.Detected(expected));
        Assert.Equal(0, report.TotalResolved);
        Assert.True(File.Exists(TemporaryPath(record)));
        pause.Continue();
        if (holdsRowLock)
        {
            Assert.Equal(1, await running.WaitAsync(BlockingLimit));
        }
        else
        {
            await AssertLostItsTransactionAsync(running);
            Assert.Equal(1, await PrepareAsync(host));
        }

        await AssertPromotedAsync(host, record);
    }

    // A promotion can still hold the lock without the row lock.
    [Fact]
    public async Task FailedScanRetention_WaitsWhileTheOriginalIsLocked()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        DateTimeOffset expired = DateTimeOffset.UtcNow.AddDays(-2);
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.ScanFailed,
            FileStorageState.Quarantine,
            Size,
            expired);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(_content)).ToLowerInvariant();
        record.ScanCompletedAtUtc = expired;
        record.LastScanFailureCode = ScanFailureCode.StorageError;
        await _context.InsertAsync(record);
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> host = CreateHost();
        _ = StoredFileOpener.TryOpenRead(QuarantinePath(record), Size, bufferSize: 0, out FileStream? original);
        using (original)
        {
            Assert.Equal(0, StorageDisk.Default.TryLock(original!.SafeFileHandle));

            StorageMaintenanceReport waiting = await _context.EnforceAsync(
                options => options.ScanFailedRetentionDays = 1,
                host.Services);

            Assert.Equal(0, waiting.TotalResolved);
            Assert.Equal(1, waiting.Detected(StorageFinding.UnverifiableEntry));
            AssertComplete(QuarantinePath(record));
        }

        StorageMaintenanceReport released = await _context.EnforceAsync(
            options => options.ScanFailedRetentionDays = 1,
            host.Services);
        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(string.Empty, DescribeStorage());
    }

    [Fact]
    public async Task Maintenance_CountsLeftoversTowardTheCircuitBreaker()
    {
        TryUseFilesystems(two: false);
        Guid ownerId = await _context.CreateOwnerAsync();
        var leftovers = new List<string>();
        using WebApplicationFactory<Program> host = CreateHost();
        for (int index = 0; index < 3; index++)
        {
            FileRecord record = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean);
            await _context.InsertAsync(record);
            WriteFile(CleanPath(record), record.SizeBytes);
            leftovers.Add(WriteFile(TemporaryPath(record), record.SizeBytes, Old));
        }

        StorageMaintenanceReport held = await _context.EnforceAsync(
            options => options.MaximumActionsPerPass = 2,
            host.Services);

        Assert.Equal(1, held.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(3, held.Detected(StorageFinding.InterruptedPromotion));
        Assert.All(leftovers, path => Assert.True(File.Exists(path)));

        StorageMaintenanceReport enforced = await _context.EnforceAsync(services: host.Services);
        Assert.Equal(3, enforced.Resolved(StorageFinding.InterruptedPromotion));
        Assert.All(leftovers, path => Assert.False(File.Exists(path)));
    }

    // ------------------------------------------------------------------ helpers

    // Returns false if this machine has no second filesystem to use. The second one is reached
    // through a link, because tests cannot mount; the bytes are really copied between the two.
    private bool TryUseFilesystems(bool two)
    {
        if (!two)
        {
            Directory.CreateDirectory(QuarantineRoot);
            return true;
        }

        var probe = new StorageSpaceProbe();
        if (!OperatingSystem.IsLinux()
            || !Directory.Exists(SharedMemory)
            || probe.Read(SharedMemory).FilesystemId == probe.Read(_root).FilesystemId)
        {
            return false;
        }

        string other = Path.Combine(SharedMemory, $"filesentry-{Guid.NewGuid():N}");
        _directories.Add(other);
        Directory.CreateDirectory(other);
        Directory.CreateSymbolicLink(QuarantineRoot, other);
        return true;
    }

    // Replaces one empty area with a link to the other one.
    private void LinkAreas(bool cleanIsTheLink)
    {
        (string link, string target) = cleanIsTheLink
            ? (CleanRoot, QuarantineRoot)
            : (QuarantineRoot, CleanRoot);
        File.Delete(Path.Combine(link, StorageMarker.FileName));
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, target);
    }

    private WebApplicationFactory<Program> CreateHost(out Func<ControlledStorageGate> gate) =>
        WithControlledGate(CreateHost(), out gate);

    private WebApplicationFactory<Program> CreateHost(params IInterceptor[] interceptors)
    {
        MarkStorage(_factory, _root);
        return _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.ConfigureDbContext<FileSentryDbContext>(options =>
                options.AddInterceptors(interceptors)))
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:RootPath"] = _root,
                    ["StorageCapacity:MinimumFreeBytes"] = (10 * 1024 * 1024).ToString(),
                    ["StorageCapacity:MaximumTotalBytes"] = (1024 * 1024 * 1024).ToString()
                })));
    }

    private string QuarantinePath(FileRecord record) => Path.Combine(QuarantineRoot, record.StorageName);

    private string CleanPath(FileRecord record) => Path.Combine(CleanRoot, record.StorageName);

    private string TemporaryPath(FileRecord record) => CleanPath(record) + ".promoting";

    private static long[] LengthOf(string path) => File.Exists(path) ? [new FileInfo(path).Length] : [];

    private string DescribeStorage() => string.Join(
        '\n',
        new[] { QuarantineRoot, CleanRoot }
            .SelectMany(root => StoredFiles(root))
            .Select(path => new FileInfo(path))
            .Select(file => $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal));

    // Has the size of the other files of these tests.
    private static byte[] CreateDocument()
    {
        byte[] empty = Create(0);
        return Create(Size - empty.Length);

        static byte[] Create(int length)
        {
            using var document = new MemoryStream();
            document.Write(TestFileContent.Docx());
            using (var archive = new ZipArchive(document, ZipArchiveMode.Update, leaveOpen: true))
            using (Stream part = archive.CreateEntry("word/part.bin", CompressionLevel.NoCompression).Open())
            {
                part.Write(new byte[length]);
            }

            return document.ToArray();
        }
    }

    private Task<FileRecord> InsertScannedCleanAsync() => InsertScannedAsync(ScanAttemptResult.Clean);

    // A record whose scan is complete and that only waits for the result to be applied.
    private async Task<FileRecord> InsertScannedAsync(ScanAttemptResult result)
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Scanning,
            FileStorageState.Quarantine,
            Size);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(_content)).ToLowerInvariant();
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = record.CreatedAtUtc;
        record.ActiveScanAttemptId = Guid.NewGuid();
        await _context.InsertAsync(record, new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = record.CreatedAtUtc,
            CompletedAtUtc = record.CreatedAtUtc,
            Result = result
        });
        return record;
    }

    private async Task<int> PrepareAsync(
        WebApplicationFactory<Program> host,
        StoredFilePromotionObserver? observer = null,
        CancellationToken cancellationToken = default,
        StorageDisk? disk = null)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        FileScanWorkflowService workflow = CreateWorkflow(scope, observer ?? (_ => { }), disk);
        return await Task.Run(() => workflow.PrepareDurableWorkAsync(cancellationToken), CancellationToken.None)
            .WaitAsync(2 * BlockingLimit, CancellationToken.None);
    }

    private FileScanWorkflowService CreateWorkflow(
        AsyncServiceScope scope,
        StoredFilePromotionObserver observer,
        StorageDisk? disk) => ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
            scope.ServiceProvider,
            Options.Create(new ScannerWorkerOptions()),
            _time,
            observer,
            disk ?? StorageDisk.Default);

    // Whether a worker would scan any file now.
    private async Task<bool> TryClaimAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await CreateWorkflow(scope, _ => { }, disk: null).TryClaimNextAsync(default) is not null;
    }

    private async Task<ScanAttempt> LoadAttemptAsync(FileRecord record)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .ScanAttempts.AsNoTracking()
            .SingleAsync(attempt => attempt.FileRecordId == record.Id);
    }

    private static StoredFilePromotionObserver InterruptAt(StoredFilePromotionStep interruptedAt) => step =>
    {
        if (step == interruptedAt)
        {
            throw new ProcessKilled();
        }
    };

    // As .NET reports it: missing permission has its own exception type.
    private static StoredFilePromotionObserver FailAt(StoredFilePromotionStep failingAt, int error) => step =>
    {
        if (step == failingAt)
        {
            var exception = new IOException("Simulated storage error.", error);
            throw error is 1 or 13 ? new UnauthorizedAccessException("Simulated.", exception) : exception;
        }
    };

    private static StorageCapacityGuard Guard(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<StorageCapacityGuard>();

    // Asks for one upload's space, which measures the uncharged bytes the first time.
    private static async Task<long> MeasureUnchargedAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var capacity = scope.ServiceProvider.GetRequiredService<StorageCapacityService>();
        using StorageCapacityGuard.Reservation reservation =
            await capacity.ReserveUploadAsync("correlation", default);
        return Guard(host).Uncharged.CurrentBytes;
    }

    private async Task TerminateTransactionsAsync()
    {
        await using DatabaseSession session = await _context.OpenSessionAsync();
        Assert.True(await session.ScalarAsync<bool>("""
            SELECT bool_and(pg_terminate_backend(pid))
            FROM pg_stat_activity
            WHERE datname = current_database()
              AND state = 'idle in transaction'
              AND pid <> pg_backend_pid()
            """));

        // The locks are released when the sessions have ended.
        using var timeout = new CancellationTokenSource(BlockingLimit);
        while (await session.ScalarAsync<long>("""
            SELECT count(*)
            FROM pg_stat_activity
            WHERE datname = current_database()
              AND state = 'idle in transaction'
              AND pid <> pg_backend_pid()
            """) != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    // A timeout would mean that the worker is still blocked, not that it failed.
    private static async Task AssertLostItsTransactionAsync(Task<int> worker)
    {
        Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => worker.WaitAsync(BlockingLimit));
        var causes = new List<Exception>();
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            causes.Add(cause);
        }

        Assert.Contains(causes, cause => cause is DbException);
    }

    private async Task AssertUnfinishedAsync(WebApplicationFactory<Program> host, FileRecord record)
    {
        FileRecord current = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Scanning, current.Status);
        Assert.Equal(FileStorageState.Quarantine, current.StorageState);
        Assert.Equal(1, current.ScanAttemptCount);
        Assert.True(
            new[] { QuarantinePath(record), CleanPath(record) }.Any(IsComplete),
            "No complete file is left.");
        await AssertNotServedAsync(host, record);
    }

    private async Task AssertFailedAsync(
        WebApplicationFactory<Program> host,
        FileRecord record,
        ScanFailureCode expectedCode = ScanFailureCode.StorageError)
    {
        FileRecord current = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, current.Status);
        Assert.Equal(expectedCode, current.LastScanFailureCode);
        Assert.Equal(FileStorageState.Quarantine, current.StorageState);
        await AssertNotServedAsync(host, record);
    }

    private async Task AssertNotServedAsync(WebApplicationFactory<Program> host, FileRecord record)
    {
        using HttpClient client = _context.CreateClient(host);
        using HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{record.Id}/download", record.OwnerId);
        Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
        Assert.Equal("FILE_NOT_CLEAN", await ReadProblemCodeAsync(download));
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        AssertNoPathsLogged();
    }

    private async Task AssertPromotedAsync(WebApplicationFactory<Program> host, FileRecord record)
    {
        FileRecord current = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Clean, current.Status);
        Assert.Equal(FileStorageState.Clean, current.StorageState);
        Assert.Equal(1, current.ScanAttemptCount);
        Assert.Null(current.NextScanAttemptAtUtc);
        Assert.Null(current.ActiveScanAttemptId);
        Assert.Single(
            await _context.LoadAuditsAsync(record.Id),
            audit => audit.EventType == AuditEventType.ScanClean);

        // One copy is left, and it is counted once.
        Assert.Empty(ListNames(QuarantineRoot));
        Assert.Equal([CleanPath(record)], StoredEntries(CleanRoot));
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal(0, Guard(host).ReservedBytes);
        using WebApplicationFactory<Program> later = CreateHost();
        Assert.Equal(0, await MeasureUnchargedAsync(later));

        using HttpClient client = _context.CreateClient(host);
        using HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{record.Id}/download", record.OwnerId);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(_content, await download.Content.ReadAsByteArrayAsync());
        AssertNoPathsLogged();
    }

    private void AssertNoPathsLogged()
    {
        _context.AssertLogsContainNo("maintenance.pdf", ".quarantine", ".promoting");
        Assert.DoesNotContain(_factory.LoggedExceptions, logged =>
            logged.Exception.ToString().Contains(_root, StringComparison.Ordinal));
    }

    // Reads the file as the application does, without the lock that a worker holds on its copy.
    private bool IsComplete(string path)
    {
        _ = StoredFileOpener.TryOpenRead(path, Size, bufferSize: 0, out FileStream? content);
        using (content)
        {
            byte[] actual = new byte[Size];
            content?.ReadExactly(actual);
            return content is not null && actual.AsSpan().SequenceEqual(_content);
        }
    }

    private void AssertComplete(string path) => Assert.True(IsComplete(path));

    private static async Task<string> InodeAsync(string path)
    {
        using Process stat = Process.Start(new ProcessStartInfo("stat", ["-c", "%i", path])
        {
            RedirectStandardOutput = true
        })!;
        string inode = await stat.StandardOutput.ReadToEndAsync();
        await stat.WaitForExitAsync();
        Assert.Equal(0, stat.ExitCode);
        return inode;
    }

    private sealed class ProcessKilled : Exception;

    // Stops the process instead of a commit.
    private sealed class CommitFailure(Func<bool> fails) : DbTransactionInterceptor
    {
        public bool Reached { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (fails())
            {
                Reached = true;
                throw new ProcessKilled();
            }

            return ValueTask.FromResult(result);
        }
    }

    // The flushes of one promotion, in their order.
    public enum PromotionFlush
    {
        Copy = 1,
        VerifiedFile = 2,
        CleanArea = 3,
        QuarantineArea = 4
    }

    // Recognises each flush by the file or directory it gets, so one that is left out or that does
    // not go through the disk is noticed.
    private sealed class FlushProbe : StorageDisk
    {
        public const int Einval = 22;

        public PromotionFlush? Failing { get; set; }

        public int Error { get; init; } = 5;

        public Action OnFailure { get; init; } = () => { };

        // Runs before the original is locked.
        public Action OnLock { get; init; } = () => { };

        public int? LockError { get; init; }

        public int Failures { get; private set; }

        public List<PromotionFlush> Flushed { get; } = [];

        public override int TryLock(SafeFileHandle handle)
        {
            OnLock();
            return LockError ?? base.TryLock(handle);
        }

        public override void Flush(SafeFileHandle handle)
        {
            string path = new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget!;
            PromotionFlush flush = path.EndsWith(".promoting", StringComparison.Ordinal)
                ? PromotionFlush.Copy
                : File.Exists(path)
                    ? PromotionFlush.VerifiedFile
                    : path.EndsWith("clean", StringComparison.Ordinal)
                        ? PromotionFlush.CleanArea
                        : PromotionFlush.QuarantineArea;
            Flushed.Add(flush);
            if (flush != Failing)
            {
                base.Flush(handle);
                return;
            }

            Failures++;
            OnFailure();
            if (Error != Einval)
            {
                throw new StorageFlushException(Error);
            }

            // The kernel refuses to flush this file.
            using SafeFileHandle unflushable = File.OpenHandle("/proc/self/status");
            base.Flush(unflushable);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Stops a worker the first time it reaches a step.
    private sealed class Pause(StoredFilePromotionStep pausedAt) : IDisposable
    {
        private readonly TaskCompletionSource _reached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _continue = new();

        public Task Reached => _reached.Task;

        public void Observe(StoredFilePromotionStep step)
        {
            if (step == pausedAt && _reached.TrySetResult())
            {
                Assert.True(_continue.Wait(BlockingLimit));
            }
        }

        public void Continue() => _continue.Set();

        // Never leaves a worker blocked when a test fails.
        public void Dispose() => _continue.Set();
    }
}
