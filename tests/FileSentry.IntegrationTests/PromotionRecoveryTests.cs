using System.Data.Common;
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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(Size);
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
                Copied or Published => [Size],
                _ => []
            };
            Assert.Equal(temporary, LengthOf(TemporaryPath(record)));
            Assert.Equal(
                interruptedAt is Published or RemovingOriginal or OriginalRemoved ? [Size] : [],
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
        using WebApplicationFactory<Program> host = CreateHost();

        Assert.Equal(1, await PrepareAsync(host));

        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(record.Id))!.Status);
        Assert.Equal(other, File.ReadAllBytes(TemporaryPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(CleanPath(record)));
        Assert.Empty(LengthOf(QuarantinePath(record)));
        AssertNoPathsLogged();
    }

    // ------------------------------------------------------------------ one directory for both areas

    // The file in clean storage is then the original itself, and removing it would lose the file.
    // The areas become one only after the start, because the API does not start with such storage.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AreasThatAreOneDirectory_KeepTheOnlyFile(bool cleanIsTheLink)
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

        Assert.Equal(1, await PrepareAsync(host));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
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
        using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        if (oneDirectoryBefore)
        {
            LinkAreas(cleanIsTheLink: true);
        }

        File.WriteAllBytes(QuarantinePath(record), _content);

        Assert.Equal(1, await PrepareAsync(host, step =>
        {
            if (step == RemovingOriginal)
            {
                Directory.Move(CleanRoot, Path.Combine(_root, "before"));
                Directory.Move(replacement, CleanRoot);
            }
        }));

        await AssertFailedAsync(host, record);
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(other, File.ReadAllBytes(CleanPath(record)));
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
        Assert.Empty(Directory.EnumerateFileSystemEntries(CleanRoot));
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

    // A worker that lost its database connection keeps copying although another one took over.
    [Theory]
    [InlineData(Copying, true)]
    [InlineData(Copied, true)]
    [InlineData(Published, true)]
    [InlineData(RemovingOriginal, true)]
    [InlineData(Copying, false)]
    [InlineData(Copied, false)]
    public async Task WorkerWithoutItsLock_CannotDisturbTheNextOne(
        StoredFilePromotionStep lostAt,
        bool nextFinishesFirst)
    {
        // Relies on publishing the open file, which only Linux has.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
        using WebApplicationFactory<Program> lostHost = CreateHost();
        using WebApplicationFactory<Program> nextHost = CreateHost();
        using var lostPause = new Pause(lostAt);
        using var nextPause = new Pause(Copying);
        Task<int> lost = Task.Run(() => PrepareAsync(lostHost, lostPause.Observe));
        await lostPause.Reached.WaitAsync(BlockingLimit);
        await TerminateTransactionsAsync();

        Task<int> next = Task.Run(() => PrepareAsync(
            nextHost,
            nextFinishesFirst ? null : nextPause.Observe));
        if (nextFinishesFirst)
        {
            Assert.Equal(1, await next.WaitAsync(BlockingLimit));
        }
        else
        {
            await nextPause.Reached.WaitAsync(BlockingLimit);
        }

        lostPause.Continue();
        // Its transaction is gone, so it can store no result.
        await AssertLostItsTransactionAsync(lost);

        nextPause.Continue();
        Assert.Equal(1, await next.WaitAsync(BlockingLimit));
        await AssertPromotedAsync(nextHost, record);
        Assert.Equal(0, Guard(lostHost).ReservedBytes);
    }

    // The owner can delete the file as soon as the lock is gone.
    [Theory]
    [InlineData(Copying)]
    [InlineData(Copied)]
    [InlineData(Published)]
    [InlineData(RemovingOriginal)]
    public async Task WorkerWithoutItsLock_CannotBringADeletedFileBack(StoredFilePromotionStep lostAt)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        TryUseFilesystems(two: false);
        FileRecord record = await InsertScannedCleanAsync();
        File.WriteAllBytes(QuarantinePath(record), _content);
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
            Assert.Equal(1, await PrepareAsync(host, step =>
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

        await AssertFailedAsync(host, record);
        Assert.Equal([Size], LengthOf(TemporaryPath(record)));
        Assert.Equal(_content, File.ReadAllBytes(QuarantinePath(record)));
        Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);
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
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, target);
    }

    private WebApplicationFactory<Program> CreateHost() => _factory.WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:RootPath"] = _root,
                ["StorageCapacity:MinimumFreeBytes"] = (10 * 1024 * 1024).ToString(),
                ["StorageCapacity:MaximumTotalBytes"] = (1024 * 1024 * 1024).ToString()
            })));

    private string QuarantinePath(FileRecord record) => Path.Combine(QuarantineRoot, record.StorageName);

    private string CleanPath(FileRecord record) => Path.Combine(CleanRoot, record.StorageName);

    private string TemporaryPath(FileRecord record) => CleanPath(record) + ".promoting";

    private static long[] LengthOf(string path) => File.Exists(path) ? [new FileInfo(path).Length] : [];

    private string DescribeStorage() => string.Join(
        '\n',
        new[] { QuarantineRoot, CleanRoot }
            .SelectMany(root => new DirectoryInfo(root).EnumerateFiles())
            .Select(file => $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal));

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
        CancellationToken cancellationToken = default)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var workflow = ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
            scope.ServiceProvider,
            Options.Create(new ScannerWorkerOptions()),
            _time,
            observer ?? (_ => { }));
        return await Task.Run(() => workflow.PrepareDurableWorkAsync(cancellationToken), CancellationToken.None)
            .WaitAsync(2 * BlockingLimit, CancellationToken.None);
    }

    private static StoredFilePromotionObserver InterruptAt(StoredFilePromotionStep interruptedAt) => step =>
    {
        if (step == interruptedAt)
        {
            throw new ProcessKilled();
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
        await AssertNotServedAsync(host, record);
    }

    private async Task AssertFailedAsync(WebApplicationFactory<Program> host, FileRecord record)
    {
        FileRecord current = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, current.Status);
        Assert.Equal(ScanFailureCode.StorageError, current.LastScanFailureCode);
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
        Assert.Empty(Directory.EnumerateFileSystemEntries(QuarantineRoot));
        Assert.Equal([CleanPath(record)], Directory.GetFileSystemEntries(CleanRoot));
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

    private sealed class ProcessKilled : Exception;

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
