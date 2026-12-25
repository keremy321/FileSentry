using System.Net;
using System.Net.Http.Headers;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Scanning, promotion, and download must reject the same entries: anything that is not a
// readable, single-link, regular file of the recorded size. Every call that could wait for a
// FIFO has a time limit, so a regression fails instead of hanging.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StoredFileOpeningTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int Size = 4096;
    private const int MaximumAttempts = 3;

    private static readonly TimeSpan BlockingLimit = TimeSpan.FromSeconds(30);

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    // A FIFO or an unreadable file left behind must not affect other tests.
    public Task DisposeAsync() => _context.ResetAsync();

    // The content of every record created here: NewRecord stores the hash of zero bytes.
    private static byte[] Expected => new byte[Size];

    public enum Entry
    {
        SymbolicLink,
        DanglingLink,
        HardLink,
        Fifo,
        Directory,
        Shorter,
        Longer,
        Unreadable,
        Missing,

        // The recorded size, but other bytes.
        OtherContent,

        // Too short to be the file, and not an incomplete copy of it either.
        ShorterOtherContent,

        // A complete and correct copy.
        Valid
    }

    // ------------------------------------------------------------------ scanning

    [Theory]
    [InlineData(Entry.SymbolicLink, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.DanglingLink, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.HardLink, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.Fifo, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.Directory, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.Unreadable, ScanFailureCode.StorageError, true)]
    [InlineData(Entry.Shorter, ScanFailureCode.StorageError, false)]
    [InlineData(Entry.Longer, ScanFailureCode.StorageError, false)]
    [InlineData(Entry.Missing, ScanFailureCode.FileMissing, false)]
    public async Task Scan_RejectsTheEntry_AndRetriesAtMostTheConfiguredAttempts(
        Entry entry,
        ScanFailureCode expectedCode,
        bool retried)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertAsync(FileRecordStatus.PendingScan);
        string path = _context.QuarantinePath(record.Id);
        string before = Create(entry, path);
        var scanner = new CountingScanner();
        var time = new ManualTime();

        Assert.True(await ProcessNextAsync(scanner, time));

        FileRecord failed = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, failed.Status);
        Assert.Equal(expectedCode, failed.LastScanFailureCode);
        Assert.Equal(retried, failed.NextScanAttemptAtUtc is not null);
        // Not due yet, so nothing is processed in a tight loop.
        Assert.Equal(0, await PrepareAsync(time));
        Assert.False(await ProcessNextAsync(scanner, time));

        int attempts = 1;
        for (; attempts < 10; attempts++)
        {
            time.Now += TimeSpan.FromHours(1);
            await PrepareAsync(time);
            if (!await ProcessNextAsync(scanner, time))
            {
                break;
            }
        }

        Assert.Equal(retried ? MaximumAttempts : 1, attempts);
        FileRecord terminal = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, terminal.Status);
        Assert.Equal(expectedCode, terminal.LastScanFailureCode);
        Assert.Null(terminal.NextScanAttemptAtUtc);
        Assert.Equal(0, scanner.Calls);
        await AssertKeptAndChargedAsync(terminal, path, before);
    }

    [Fact]
    public async Task Scan_FileThatBecomesReadableAgain_IsScannedAndPromoted()
    {
        if (!CanCreate(Entry.Unreadable))
        {
            return;
        }

        FileRecord record = await InsertAsync(FileRecordStatus.PendingScan);
        string path = _context.QuarantinePath(record.Id);
        Create(Entry.Unreadable, path);
        var scanner = new CountingScanner();
        var time = new ManualTime();
        Assert.True(await ProcessNextAsync(scanner, time));

        SetReadable(path);
        time.Now += TimeSpan.FromHours(1);
        await PrepareAsync(time);
        Assert.True(await ProcessNextAsync(scanner, time));

        Assert.Equal(1, scanner.Calls);
        Assert.Equal(Size, scanner.BytesRead);
        await AssertPromotedAsync(record.Id);
        Assert.Equal(0, CountOpenHandles(_context.CleanPath(record.Id)));
    }

    // ------------------------------------------------------------------ promotion

    [Theory]
    [InlineData(Entry.SymbolicLink)]
    [InlineData(Entry.DanglingLink)]
    [InlineData(Entry.HardLink)]
    [InlineData(Entry.Fifo)]
    [InlineData(Entry.Directory)]
    [InlineData(Entry.Shorter)]
    [InlineData(Entry.Longer)]
    [InlineData(Entry.Unreadable)]
    public async Task Promotion_RejectsTheQuarantinedEntry_AndMovesNothing(Entry entry)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        string path = _context.QuarantinePath(record.Id);
        string before = Create(entry, path);

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.NotNull(failed.NextScanAttemptAtUtc);
        Assert.Empty(ListNames(factory.CleanRootPath));
        await AssertKeptAndChargedAsync(failed, path, before);
    }

    [Theory]
    [InlineData(Entry.SymbolicLink)]
    [InlineData(Entry.DanglingLink)]
    [InlineData(Entry.HardLink)]
    [InlineData(Entry.Fifo)]
    [InlineData(Entry.Directory)]
    [InlineData(Entry.ShorterOtherContent)]
    [InlineData(Entry.Longer)]
    [InlineData(Entry.Unreadable)]
    [InlineData(Entry.OtherContent)]
    public async Task Promotion_NeverReplacesAnEntryInCleanStorage(Entry entry)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.QuarantinePath(record.Id), Size);
        string cleanPath = _context.CleanPath(record.Id);
        string before = Create(entry, cleanPath);

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.Equal(Expected, File.ReadAllBytes(_context.QuarantinePath(record.Id)));
        await AssertKeptAndChargedAsync(failed, cleanPath, before);
    }

    // The temporary name of the copy is occupied by something a promotion did not write.
    [Theory]
    [InlineData(Entry.SymbolicLink)]
    [InlineData(Entry.DanglingLink)]
    [InlineData(Entry.HardLink)]
    [InlineData(Entry.Fifo)]
    [InlineData(Entry.Directory)]
    public async Task Promotion_NeverWritesThroughAnEntryWithTheTemporaryName(Entry entry)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.QuarantinePath(record.Id), Size);
        string temporaryPath = _context.PromotionPath(record.Id);
        string before = Create(entry, temporaryPath);

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.False(File.Exists(_context.CleanPath(record.Id)));
        Assert.Equal(Expected, File.ReadAllBytes(_context.QuarantinePath(record.Id)));
        await AssertKeptAndChargedAsync(failed, temporaryPath, before);
    }

    // The state after a promotion moved the file but stopped before the database commit.
    [Theory]
    [InlineData(Entry.SymbolicLink)]
    [InlineData(Entry.DanglingLink)]
    [InlineData(Entry.HardLink)]
    [InlineData(Entry.Fifo)]
    [InlineData(Entry.Directory)]
    [InlineData(Entry.Shorter)]
    [InlineData(Entry.Longer)]
    [InlineData(Entry.OtherContent)]
    public async Task ResumedPromotion_RejectsTheEntryInCleanStorage(Entry entry)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        string cleanPath = _context.CleanPath(record.Id);
        string before = Create(entry, cleanPath);

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        // There is nothing in quarantine to scan again, and a retry would report the bytes as
        // missing although they are not.
        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.Null(failed.NextScanAttemptAtUtc);
        await AssertKeptAndChargedAsync(failed, cleanPath, before);
    }

    [Fact]
    public async Task ResumedPromotion_AcceptsTheUploadedFile()
    {
        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.CleanPath(record.Id), Size);

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        await AssertPromotedAsync(record.Id);
    }

    [Fact]
    public async Task ResumedPromotion_WaitsWhileTheCleanFileIsUnreadable()
    {
        if (!CanCreate(Entry.Unreadable))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        string cleanPath = _context.CleanPath(record.Id);
        string before = Create(Entry.Unreadable, cleanPath);
        var time = new ManualTime();
        for (int attempt = 0; attempt < MaximumAttempts + 2; attempt++)
        {
            Assert.Equal(0, await PrepareAsync(time));
            FileRecord waiting = (await _context.LoadRecordAsync(record.Id))!;
            Assert.Equal(FileRecordStatus.Scanning, waiting.Status);
            Assert.True(waiting.NextScanAttemptAtUtc > time.Now);
            Assert.Equal(1, waiting.ScanAttemptCount);
            await AssertKeptAndChargedAsync(waiting, cleanPath, before);
            time.Now += TimeSpan.FromHours(1);
        }

        SetReadable(cleanPath);
        Assert.Equal(1, await PrepareAsync(time));

        await AssertPromotedAsync(record.Id);
    }

    // The file already arrived in clean storage, so failing the attempt would scan an empty
    // quarantine and lose a complete file.
    [Theory]
    [InlineData("quarantine")]
    [InlineData("quarantine", "clean")]
    public async Task ResumedPromotion_WaitsWhileAnAreaIsUnavailable(params string[] areas)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.CleanPath(record.Id), Size);
        string[] roots = [.. areas.Select(area => Path.Combine(factory.StorageRootPath, area))];
        var time = new ManualTime();
        foreach (string root in roots)
        {
            SetDirectoryMode(root, UnixFileMode.None);
        }

        try
        {
            for (int attempt = 0; attempt < MaximumAttempts + 2; attempt++)
            {
                Assert.Equal(0, await PrepareAsync(time));
                time.Now += TimeSpan.FromHours(1);
            }
        }
        finally
        {
            foreach (string root in roots)
            {
                RestoreDirectoryMode(root);
            }
        }

        FileRecord waiting = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Scanning, waiting.Status);
        Assert.Equal(1, waiting.ScanAttemptCount);
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.Equal(1, await PrepareAsync(time));
        await AssertPromotedAsync(record.Id);
    }

    [Fact]
    public async Task ResumedPromotion_ThatWaits_IsCheckedWithGrowingDelays_AndHoldsUpNoOtherFile()
    {
        if (!CanCreate(Entry.Unreadable))
        {
            return;
        }

        var time = new ManualTime();
        FileRecord unreadable = await InsertScannedCleanAsync(time.Now);
        Create(Entry.Unreadable, _context.CleanPath(unreadable.Id));
        FileRecord readable = await InsertScannedCleanAsync(time.Now.AddSeconds(1));
        WriteFile(_context.CleanPath(readable.Id), Size);
        time.Now += TimeSpan.FromSeconds(2);

        // The unreadable file comes first and must not end the batch.
        Assert.Equal(1, await PrepareAsync(time));
        await AssertPromotedAsync(readable.Id);

        var delays = new List<double>();
        for (int check = 0; check < 6; check++)
        {
            FileRecord waiting = (await _context.LoadRecordAsync(unreadable.Id))!;
            DateTimeOffset due = waiting.NextScanAttemptAtUtc!.Value;
            delays.Add(Math.Round((due - time.Now).TotalSeconds));
            time.Now = due;
            Assert.Equal(0, await PrepareAsync(time));
        }

        // From the configured first delay, doubling the time since the scan, up to the maximum.
        Assert.Equal([5, 7, 14, 28, 56, 60], delays);
    }

    [Fact]
    public async Task Promotion_WithNothingStored_IsMissing()
    {
        FileRecord record = await InsertScannedCleanAsync();

        Assert.Equal(1, await PrepareAsync(new ManualTime()));

        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.FileMissing);
        Assert.Null(failed.NextScanAttemptAtUtc);
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
    }

    [Theory]
    [InlineData("quarantine", false)]
    [InlineData("clean", false)]
    [InlineData("quarantine", true)]
    [InlineData("clean", true)]
    public async Task Promotion_WaitsWhileAnAreaIsUnavailable(string area, bool missing)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.QuarantinePath(record.Id), Size);
        string root = Path.Combine(factory.StorageRootPath, area);
        string away = Path.Combine(factory.StorageRootPath, $"{area}-{Guid.NewGuid():N}");
        var time = new ManualTime();
        if (missing)
        {
            Directory.Move(root, away);
        }
        else
        {
            SetDirectoryMode(root, UnixFileMode.None);
        }

        try
        {
            for (int attempt = 0; attempt < MaximumAttempts + 2; attempt++)
            {
                Assert.Equal(0, await PrepareAsync(time));
                await AssertWaitingAsync(record);
                time.Now += TimeSpan.FromHours(1);
            }
        }
        finally
        {
            if (missing)
            {
                Directory.Move(away, root);
            }

            RestoreDirectoryMode(root);
        }

        Assert.Equal(Expected, File.ReadAllBytes(_context.QuarantinePath(record.Id)));
        Assert.Equal(1, await PrepareAsync(time));
        await AssertPromotedAsync(record.Id);
    }

    [Fact]
    public async Task ReadOnlyCleanStorage_KeepsEveryFileWaiting_AndItsOwnerCanDeleteIt()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        var time = new ManualTime();
        var records = new List<FileRecord>();
        for (int index = 0; index < 4; index++)
        {
            records.Add(await InsertScannedCleanAsync());
            WriteFile(_context.QuarantinePath(records[index].Id), Size);
        }

        FileRecord deleted = records[0];
        using HttpClient client = _context.CreateClient(factory);
        SetDirectoryMode(factory.CleanRootPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            for (int attempt = 0; attempt < MaximumAttempts + 2; attempt++)
            {
                Assert.Equal(0, await PrepareAsync(time));
                foreach (FileRecord record in records)
                {
                    await AssertWaitingAsync(record);
                }

                time.Now += TimeSpan.FromHours(1);
            }

            using HttpResponseMessage response = await _context.SendAsync(
                client, HttpMethod.Delete, $"/api/v1/files/{deleted.Id}", deleted.OwnerId);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.False(File.Exists(_context.QuarantinePath(deleted.Id)));
            Assert.Equal(0, await _context.GetChargedBytesAsync(deleted.OwnerId));
        }
        finally
        {
            RestoreDirectoryMode(factory.CleanRootPath);
        }

        Assert.Equal(3, await PrepareAsync(time));
        foreach (FileRecord record in records.Skip(1))
        {
            await AssertPromotedAsync(record.Id);
            Assert.Equal(1, (await _context.LoadRecordAsync(record.Id))!.ScanAttemptCount);
        }

        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(deleted.Id))!.Status);
    }

    // For example a bad sector in the original: this one file waits for good.
    [Fact]
    public async Task LastingStorageErrorOfOneFile_HoldsUpNoOtherFile_AndIsRetriedWithGrowingDelays()
    {
        var time = new ManualTime();
        FileRecord failing = await InsertScannedCleanAsync(time.Now);
        FileRecord other = await InsertScannedCleanAsync(time.Now.AddSeconds(1));
        WriteFile(_context.QuarantinePath(failing.Id), Size);
        WriteFile(_context.QuarantinePath(other.Id), Size);
        time.Now += TimeSpan.FromSeconds(2);
        int failures = 0;
        void Fail(StoredFilePromotionStep step)
        {
            if (step == StoredFilePromotionStep.Copying && File.Exists(_context.PromotionPath(failing.Id)))
            {
                failures++;
                throw new IOException("Simulated I/O error.", 5);
            }
        }

        // The failing file comes first and must not end the batch.
        Assert.Equal(1, await PrepareAsync(time, Fail));
        await AssertPromotedAsync(other.Id);

        var delays = new List<double>();
        for (int check = 0; check < 6; check++)
        {
            Assert.Equal(check + 1, failures);
            // Not tried again before it is due.
            Assert.Equal(0, await PrepareAsync(time, Fail));
            Assert.Equal(check + 1, failures);
            await AssertWaitingAsync(failing);
            DateTimeOffset due = (await _context.LoadRecordAsync(failing.Id))!.NextScanAttemptAtUtc!.Value;
            delays.Add(Math.Round((due - time.Now).TotalSeconds));
            time.Now = due;
            Assert.Equal(0, await PrepareAsync(time, Fail));
        }

        Assert.Equal([5, 7, 14, 28, 56, 60], delays);
    }

    // The quarantined file is replaced after it was checked and before it is removed. The copy
    // reads the checked file, so the replacement reaches clean storage in no case, cannot block the
    // worker, and is not removed in place of the original either.
    [Theory]
    [InlineData(Entry.SymbolicLink, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.HardLink, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.Fifo, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.Directory, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.Longer, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.OtherContent, StoredFilePromotionStep.Starting)]
    [InlineData(Entry.Fifo, StoredFilePromotionStep.Copied)]
    [InlineData(Entry.OtherContent, StoredFilePromotionStep.RemovingOriginal)]
    public async Task Promotion_FileReplacedAfterItsCheck_IsNeverPromotedOrRemoved(
        Entry replacement,
        StoredFilePromotionStep replacedAt)
    {
        if (!CanCreate(replacement))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        string quarantinePath = WriteFile(_context.QuarantinePath(record.Id), Size);
        string before = string.Empty;

        int finalized = await PrepareAsync(new ManualTime(), step =>
        {
            if (step == replacedAt)
            {
                File.Delete(quarantinePath);
                before = Create(replacement, quarantinePath);
            }
        });

        Assert.Equal(1, finalized);
        FileRecord failed = await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.Equal([Path.GetFileName(quarantinePath)], ListNames(factory.CleanRootPath));
        Assert.Equal(Expected, File.ReadAllBytes(_context.CleanPath(record.Id)));
        await AssertKeptAndChargedAsync(failed, quarantinePath, before);
    }

    // A copy that fails must not remove an entry that did not come from it.
    [Fact]
    public async Task Promotion_FailingCopy_KeepsASpecialFileInCleanStorage()
    {
        if (!CanCreate(Entry.Fifo))
        {
            return;
        }

        FileRecord record = await InsertScannedCleanAsync();
        WriteFile(_context.QuarantinePath(record.Id), Size);
        string cleanPath = _context.CleanPath(record.Id);

        Assert.Equal(1, await PrepareAsync(new ManualTime(), step =>
        {
            if (step != StoredFilePromotionStep.Copying)
            {
                return;
            }

            CreateFifo(cleanPath);
            // Real filesystem exceptions carry the path too, and it must not reach the logs.
            // EINVAL is not known to concern all of storage, so the promotion fails.
            throw new IOException($"Simulated copy failure of '{cleanPath}'.", 22);
        }));

        await AssertPromotionFailedAsync(record.Id, ScanFailureCode.StorageError);
        Assert.Equal([Path.GetFileName(cleanPath)], ListNames(factory.CleanRootPath));
        Assert.Equal(Expected, File.ReadAllBytes(_context.QuarantinePath(record.Id)));
    }

    // ------------------------------------------------------------------ download

    [Theory]
    [InlineData(Entry.SymbolicLink)]
    [InlineData(Entry.DanglingLink)]
    [InlineData(Entry.HardLink)]
    [InlineData(Entry.Fifo)]
    [InlineData(Entry.Directory)]
    [InlineData(Entry.Shorter)]
    [InlineData(Entry.Longer)]
    [InlineData(Entry.Unreadable)]
    [InlineData(Entry.Missing)]
    public async Task Download_RejectsTheEntry_WithTheSameResponse(Entry entry)
    {
        if (!CanCreate(entry))
        {
            return;
        }

        FileRecord record = await InsertAsync(FileRecordStatus.Clean, FileStorageState.Clean);
        string path = _context.CleanPath(record.Id);
        string before = Create(entry, path);
        using HttpClient client = _context.CreateClient();

        using HttpResponseMessage response = await DownloadAsync(client, record.Id, record.OwnerId);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("FILE_CONTENT_UNAVAILABLE", await ReadProblemCodeAsync(response));
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("The clean file content is not available.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(factory.StorageRootPath, body, StringComparison.Ordinal);

        // Another user learns nothing, whatever the state of the bytes is.
        Guid stranger = await _context.CreateOwnerAsync();
        using HttpResponseMessage foreign = await DownloadAsync(client, record.Id, stranger);
        using HttpResponseMessage unknown = await DownloadAsync(client, Guid.NewGuid(), stranger);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("FILE_NOT_FOUND", await ReadProblemCodeAsync(foreign));

        FileRecord unchanged = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Clean, unchanged.Status);
        Assert.Empty(await _context.LoadAuditsAsync(record.Id));
        await AssertKeptAndChargedAsync(unchanged, path, before);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(Size, false)]
    [InlineData(Size, true)]
    [InlineData(3 * 1024 * 1024, false)]
    public async Task Download_ValidFile_IsUnchanged_AndReleasesTheFile(int size, bool range)
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Clean,
            FileStorageState.Clean,
            size);
        await _context.InsertAsync(record);
        string path = WriteFile(_context.CleanPath(record.Id), size);
        using HttpClient client = _context.CreateClient();

        using HttpResponseMessage response = await DownloadAsync(client, record.Id, record.OwnerId, range);

        // Range requests are not supported and get the complete file.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(size, response.Content.Headers.ContentLength);
        Assert.Null(response.Content.Headers.ContentRange);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(new byte[size], await response.Content.ReadAsByteArrayAsync());
        if (OperatingSystem.IsLinux())
        {
            await WaitUntilAsync(() => CountOpenHandles(path) == 0, "the download released its file");
        }
    }

    [Fact]
    public async Task Download_CancelledBeforeTheAuditIsStored_ReleasesTheFile()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        FileRecord record = await InsertAsync(FileRecordStatus.Clean, FileStorageState.Clean);
        string path = WriteFile(_context.CleanPath(record.Id), Size);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        // The cancelled query is logged with its exception, which other tests do not expect in the
        // shared log.
        var access = ActivatorUtilities.CreateInstance<FileAccessService>(
            scope.ServiceProvider,
            NullLogger<FileAccessService>.Instance);
        await using DatabaseSession blocker = await _context.OpenSessionAsync();
        await blocker.BeginAsync();
        await blocker.ExecuteAsync("""LOCK TABLE "AuditEvents" IN ACCESS EXCLUSIVE MODE""");
        using var cancellation = new CancellationTokenSource();

        Task<FileDownload> download = access.OpenDownloadAsync(
            record.OwnerId, record.Id, "correlation", cancellation.Token);
        await WaitUntilAsync(() => CountOpenHandles(path) == 1, "the download opened its file");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(0, CountOpenHandles(path));
    }

    // ------------------------------------------------------------------ helpers

    private static bool CanCreate(Entry entry) => entry switch
    {
        Entry.SymbolicLink or Entry.DanglingLink => !OperatingSystem.IsWindows(),
        Entry.HardLink or Entry.Fifo => OperatingSystem.IsLinux(),
        Entry.Unreadable => CanEnforcePosixPermissions(),
        _ => true
    };

    // Every link target and hard-linked file has the recorded size and content, so only the kind
    // of the entry can be the reason for a rejection. Returns a description for later comparison.
    private string Create(Entry entry, string path)
    {
        string outside = Path.Combine(_context.OutsideRootPath, Guid.NewGuid().ToString("N"));
        switch (entry)
        {
            case Entry.SymbolicLink:
                File.CreateSymbolicLink(path, WriteFile(outside, Size));
                break;
            case Entry.DanglingLink:
                File.CreateSymbolicLink(path, outside);
                break;
            case Entry.HardLink:
                CreateHardLink(WriteFile(outside, Size), path);
                break;
            case Entry.Fifo:
                CreateFifo(path);
                break;
            case Entry.Directory:
                Directory.CreateDirectory(path);
                break;
            case Entry.Shorter:
                WriteFile(path, Size - 1);
                break;
            case Entry.Longer:
                WriteFile(path, Size + 1);
                break;
            case Entry.Unreadable:
                WriteFile(path, Size);
                SetDirectoryMode(path, UnixFileMode.None);
                break;
            case Entry.OtherContent:
                File.WriteAllBytes(path, Enumerable.Repeat((byte)1, Size).ToArray());
                break;
            case Entry.ShorterOtherContent:
                File.WriteAllBytes(path, Enumerable.Repeat((byte)1, Size - 1).ToArray());
                break;
            case Entry.Valid:
                WriteFile(path, Size);
                break;
        }

        return Describe(path);
    }

    private static void SetReadable(string path) =>
        SetDirectoryMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    private static string Describe(string path)
    {
        FileSystemInfo? info = new DirectoryInfo(Path.GetDirectoryName(path)!)
            .EnumerateFileSystemInfos(Path.GetFileName(path))
            .SingleOrDefault();
        return info is null
            ? "absent"
            : $"{info.Attributes}|{info.LinkTarget}|{info.LastWriteTimeUtc.Ticks}|{(info as FileInfo)?.Length}";
    }

    private async Task<FileRecord> InsertAsync(
        FileRecordStatus status,
        FileStorageState state = FileStorageState.Quarantine)
    {
        FileRecord record = NewRecord(await _context.CreateOwnerAsync(), status, state, Size);
        await _context.InsertAsync(record);
        return record;
    }

    // A record whose scan completed as clean and that only waits for its promotion.
    private async Task<FileRecord> InsertScannedCleanAsync(DateTimeOffset? completedAtUtc = null)
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Scanning,
            FileStorageState.Quarantine,
            Size,
            completedAtUtc);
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
            Result = ScanAttemptResult.Clean
        });
        return record;
    }

    private async Task<bool> ProcessNextAsync(IClamAvClient scanner, TimeProvider time)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var processor = ActivatorUtilities.CreateInstance<FileScanProcessor>(
            scope.ServiceProvider,
            CreateWorkflow(scope, time, observer: null),
            scanner);
        return await Task.Run(() => processor.ProcessNextAsync(default)).WaitAsync(BlockingLimit);
    }

    private async Task<int> PrepareAsync(
        TimeProvider time,
        StoredFilePromotionObserver? observer = null)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        FileScanWorkflowService workflow = CreateWorkflow(scope, time, observer);
        return await Task.Run(() => workflow.PrepareDurableWorkAsync(default)).WaitAsync(BlockingLimit);
    }

    private static FileScanWorkflowService CreateWorkflow(
        AsyncServiceScope scope,
        TimeProvider time,
        StoredFilePromotionObserver? observer) =>
        ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
            scope.ServiceProvider,
            Options.Create(new ScannerWorkerOptions { MaximumAttempts = MaximumAttempts }),
            time,
            observer ?? (_ => { }));

    private async Task<HttpResponseMessage> DownloadAsync(
        HttpClient client,
        Guid fileId,
        Guid ownerId,
        bool range = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{fileId}/download");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _context.CreateToken(ownerId));
        request.Headers.Range = range ? new RangeHeaderValue(1, 2) : null;
        return await Task.Run(() => client.SendAsync(request)).WaitAsync(BlockingLimit);
    }

    private async Task<FileRecord> AssertPromotionFailedAsync(Guid fileId, ScanFailureCode expectedCode)
    {
        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.ScanFailed, record.Status);
        Assert.Equal(expectedCode, record.LastScanFailureCode);
        Assert.Equal(FileStorageState.Quarantine, record.StorageState);
        Assert.DoesNotContain(
            await _context.LoadAuditsAsync(fileId),
            audit => audit.EventType == AuditEventType.ScanClean);
        AssertNoPathsLogged();
        return record;
    }

    private async Task AssertPromotedAsync(Guid fileId)
    {
        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.Clean, record.Status);
        Assert.Equal(FileStorageState.Clean, record.StorageState);
        Assert.Null(record.NextScanAttemptAtUtc);
        Assert.Equal(Expected, File.ReadAllBytes(_context.CleanPath(fileId)));
        Assert.False(File.Exists(_context.QuarantinePath(fileId)));
        AssertNoPathsLogged();
    }

    private async Task AssertWaitingAsync(FileRecord record)
    {
        FileRecord waiting = (await _context.LoadRecordAsync(record.Id))!;
        Assert.Equal(FileRecordStatus.Scanning, waiting.Status);
        Assert.Equal(FileStorageState.Quarantine, waiting.StorageState);
        Assert.Equal(1, waiting.ScanAttemptCount);
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        AssertNoPathsLogged();
    }

    private async Task AssertKeptAndChargedAsync(FileRecord record, string path, string before)
    {
        Assert.Equal(before, Describe(path));
        Assert.NotEqual(FileStorageState.Deleted, record.StorageState);
        Assert.Equal(Size, await _context.GetChargedBytesAsync(record.OwnerId));
        AssertNoPathsLogged();
    }

    private void AssertNoPathsLogged()
    {
        // The original filename and the generated name must not appear either.
        _context.AssertLogsContainNo("maintenance.pdf", ".quarantine");
        Assert.DoesNotContain(factory.LoggedExceptions, logged =>
            logged.Exception.ToString().Contains(factory.StorageRootPath, StringComparison.Ordinal));
    }

    private sealed class CountingScanner : IClamAvClient
    {
        public int Calls { get; private set; }

        public long BytesRead { get; private set; }

        public Task<bool> PingAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken)
        {
            Calls++;
            using var bytes = new MemoryStream();
            await content.CopyToAsync(bytes, cancellationToken);
            BytesRead += bytes.Length;
            return ClamAvScanResult.Clean();
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
