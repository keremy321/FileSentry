using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// How the areas are laid out, and whether quarantine supports files without a name.
public enum UploadLayout
{
    OneFilesystem,
    TwoFilesystems,
    NoUnnamedFiles
}

// The way of an accepted upload to disk: the order of flushes, naming, commit, and response, what
// a failure at each point leaves, and what a stopped process leaves for storage maintenance.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class UploadDurabilityTests : IAsyncLifetime
{
    private const int Size = 300_000;
    private const string SharedMemory = "/dev/shm";
    private const string FlushData = "flush data";
    private const string Insert = "insert";
    private const string FlushDirectory = "flush directory";
    private const string Commit = "commit";
    private const string Committed = "committed";
    private const int Einval = 22;

    private readonly AuthenticationApiFactory _factory;
    private readonly StorageMaintenanceTestContext _context;
    private readonly string _root;
    private readonly List<string> _directories = [];
    private readonly byte[] _pdf = SizedPdf(Size);
    private int _earlierLogMessages;

    public UploadDurabilityTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _context = new StorageMaintenanceTestContext(factory);
        _root = Path.Combine(factory.StorageRootPath, $"upload-{Guid.NewGuid():N}");
        _directories.Add(_root);
        Directory.CreateDirectory(_root);
    }

    private string TempRoot => Path.Combine(_root, "temp");

    private string QuarantineRoot => Path.Combine(_root, "quarantine");

    public Task InitializeAsync()
    {
        _earlierLogMessages = _factory.LogMessages.Count;
        return _context.ResetAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (string directory in _directories)
        {
            Directory.Delete(directory, recursive: true);
        }

        await _context.ResetAsync();
    }

    // ------------------------------------------------------------------ order

    [Theory]
    [InlineData(UploadLayout.OneFilesystem)]
    [InlineData(UploadLayout.TwoFilesystems)]
    [InlineData(UploadLayout.NoUnnamedFiles)]
    public async Task BytesAndName_AreFlushedBeforeTheCommit_AndTheCommitComesBeforeTheResponse(UploadLayout layout)
    {
        if (!TryUse(layout))
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        long ownerKey = StorageQuotaPolicy.GetOwnerLockKey(ownerId);
        bool unnamed = layout != UploadLayout.NoUnnamedFiles;
        var events = new ConcurrentQueue<string>();
        await using DatabaseSession session = await _context.OpenSessionAsync();
        var probe = new UploadProbe(unnamed, async step =>
        {
            events.Enqueue(step);
            string[] quarantined = Names(QuarantineRoot);
            bool named = step is FlushDirectory or Commit or Committed || (step == FlushData && !unnamed);
            Assert.Equal(named ? 1 : 0, quarantined.Length);
            if (named)
            {
                Assert.Equal(_pdf, File.ReadAllBytes(quarantined[0]));
            }

            // Until its name is on disk, the temp file is still there.
            Assert.Equal(step is Commit or Committed ? 0 : 1, Names(TempRoot).Length);
            // The bytes are flushed without a database lock if they need no name for it.
            Assert.Equal(
                step is FlushData && unnamed || step is Committed ? 0 : 1,
                await _context.CountAdvisoryLocksAsync(ownerKey, granted: true));
            // Nobody sees the record before both flushes are done.
            Assert.Equal(step == Committed ? 1L : 0L, await CountRecordsAsync(session));
        });
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response = await _context.UploadAsync(client, ownerId, _pdf);
        events.Enqueue("response");

        probe.AssertNoFailures();
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(
            unnamed
                ? [FlushData, Insert, FlushDirectory, Commit, Committed, "response"]
                : [Insert, FlushData, FlushDirectory, Commit, Committed, "response"],
            events);
        FileUploadResponse upload = (await response.Content.ReadFromJsonAsync<FileUploadResponse>())!;
        FileRecord record = (await _context.LoadRecordAsync(upload.FileId))!;
        Assert.Equal([Path.Combine(QuarantineRoot, record.StorageName)], Names(QuarantineRoot));
        Assert.Empty(Names(TempRoot));
        Assert.Equal(Size, await _context.GetChargedBytesAsync(ownerId));
        AssertNothingReservedOrUncharged(host);
    }

    // ------------------------------------------------------------------ failed flushes

    public static TheoryData<UploadLayout, string, int> FailedFlushes()
    {
        var data = new TheoryData<UploadLayout, string, int>();
        foreach (UploadLayout layout in Enum.GetValues<UploadLayout>())
        {
            foreach (string step in new[] { FlushData, FlushDirectory })
            {
                // EIO, EROFS, ENOSPC, EDQUOT, and EINVAL from the kernel.
                foreach (int error in new[] { 5, 30, 28, 122, Einval })
                {
                    data.Add(layout, step, error);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FailedFlushes))]
    public async Task FailedFlush_RejectsTheUpload_AndLeavesNothing(UploadLayout layout, string failing, int error)
    {
        if (!TryUse(layout) || (error == Einval && !OperatingSystem.IsLinux()))
        {
            return;
        }

        var steps = new ConcurrentQueue<string>();
        bool outOfSpace = error is 28 or 122;
        bool fail = true;
        var probe = new UploadProbe(layout != UploadLayout.NoUnnamedFiles, step =>
        {
            steps.Enqueue(step);
            return fail && step == failing ? throw FlushFailure(error) : Task.CompletedTask;
        });
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();

        using HttpResponseMessage response = await _context.UploadAsync(client, ownerId, _pdf);

        Assert.Equal(
            outOfSpace ? HttpStatusCode.InsufficientStorage : HttpStatusCode.InternalServerError,
            response.StatusCode);
        Assert.Equal(
            outOfSpace ? StorageCapacityService.CapacityExceededCode : "UPLOAD_FAILED",
            await ReadProblemCodeAsync(response));
        // Not repeated, and nothing was committed after it.
        Assert.Equal(failing, steps.Last());
        Assert.Single(steps, failing);
        Assert.Empty(Names(TempRoot));
        // An unnamed copy uses space until it is closed.
        Assert.True(probe.Unnamed?.IsClosed ?? layout == UploadLayout.NoUnnamedFiles);
        // A link in place of the area, as in the layout with two filesystems, is never deleted
        // through. The file then stays and is counted.
        bool kept = layout == UploadLayout.TwoFilesystems && failing == FlushDirectory;
        Assert.Equal(kept ? 1 : 0, Names(QuarantineRoot).Length);
        Assert.Equal(kept ? Size : 0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, await CountRecordsAsync());
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));

        // The slot, the locks, and the reservation are free again.
        fail = false;
        using HttpResponseMessage next = await _context.UploadAsync(client, ownerId, _pdf);
        Assert.Equal(HttpStatusCode.Accepted, next.StatusCode);
        Assert.Equal(Size, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task EntryThatCannotBeRemovedAfterAFailedFlush_IsCounted_AndRemovedByMaintenance()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        var probe = new UploadProbe(unnamedFiles: true, step =>
        {
            if (step != FlushDirectory)
            {
                return Task.CompletedTask;
            }

            SetDirectoryMode(QuarantineRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            throw FlushFailure(5);
        });
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);
        try
        {
            using HttpResponseMessage response =
                await _context.UploadAsync(client, await _context.CreateOwnerAsync(), _pdf);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        finally
        {
            RestoreDirectoryMode(QuarantineRoot);
        }

        string left = Assert.Single(Names(QuarantineRoot));
        Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, await CountRecordsAsync());

        SetAge(left, Old);
        StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.Empty(Names(QuarantineRoot));
    }

    [Fact]
    public async Task FullDiskWhileTheCopyIsWritten_Returns507_AndLeavesNothing()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // The kernel refuses every write to this device with the error of a full disk.
        var probe = new UploadProbe(unnamedFiles: true, _ => Task.CompletedTask)
        {
            CreateUnnamed = () => File.OpenHandle("/dev/full", FileMode.Open, FileAccess.Write)
        };
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response =
            await _context.UploadAsync(client, await _context.CreateOwnerAsync(), _pdf);

        Assert.Equal(HttpStatusCode.InsufficientStorage, response.StatusCode);
        Assert.Empty(Names(TempRoot));
        Assert.Empty(Names(QuarantineRoot));
        Assert.Equal(0, await CountRecordsAsync());
        AssertNothingReservedOrUncharged(host);
    }

    // Without the right to search the directory, a file in it looks missing to simple checks.
    private const UnixFileMode Unwritable = UnixFileMode.UserRead | UnixFileMode.UserExecute;
    private const UnixFileMode Unsearchable = UnixFileMode.UserRead;

    // The bytes are in quarantine by then, so the upload is accepted and the leftover is counted.
    // After a failed flush the upload is rejected, and the leftover is counted as well.
    [Theory]
    [InlineData(Unwritable, FlushDirectory, HttpStatusCode.Accepted, false)]
    // The marker of temp storage cannot be read any more, so the upload is not accepted. Directly after the
    // last check of the markers, it still is.
    [InlineData(Unsearchable, FlushDirectory, HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(Unsearchable, FlushDirectory, HttpStatusCode.Accepted, true)]
    [InlineData(Unwritable, FlushData, HttpStatusCode.InternalServerError, false)]
    [InlineData(Unsearchable, FlushData, HttpStatusCode.InternalServerError, false)]
    public async Task TempFileThatCannotBeRemoved_IsCounted(
        UnixFileMode mode,
        string blockedAt,
        HttpStatusCode expected,
        bool isAfterTheLastCheck)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        bool accepted = expected == HttpStatusCode.Accepted;
        var probe = new UploadProbe(unnamedFiles: true, step =>
        {
            if (step == blockedAt)
            {
                SetDirectoryMode(TempRoot, mode);
                if (blockedAt == FlushData)
                {
                    throw FlushFailure(5);
                }
            }

            return Task.CompletedTask;
        });
        using WebApplicationFactory<Program> host =
            WithControlledGate(CreateHost(probe), out Func<ControlledStorageGate> gate);
        using HttpClient client = _context.CreateClient(host);
        gate().IsBypassed = isAfterTheLastCheck;
        Guid ownerId = await _context.CreateOwnerAsync();
        try
        {
            using HttpResponseMessage response = await _context.UploadAsync(client, ownerId, _pdf);
            Assert.Equal(expected, response.StatusCode);
        }
        finally
        {
            RestoreDirectoryMode(TempRoot);
        }

        Assert.Single(Names(TempRoot));
        Assert.Equal(accepted ? 1 : 0, Names(QuarantineRoot).Length);
        Assert.Equal(accepted ? Size : 0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // The failure to remove the file must not hide why the upload was rejected.
    [Theory]
    [InlineData(Unwritable)]
    [InlineData(Unsearchable)]
    public async Task TempFileOfATooLargeUploadThatCannotBeRemoved_IsCounted(UnixFileMode mode)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        using WebApplicationFactory<Program> host = CreateHost(probe: null);
        using HttpClient client = _context.CreateClient(host);
        MultipartBody body = MultipartBody.Create(
            SizedPdf((int)FileIngestionService.MaximumFileSizeBytes + 1));
        GatedContent content = body.ToGatedContent(body.FileStart + Size);
        Guid ownerId = await _context.CreateOwnerAsync();
        Task<HttpResponseMessage> upload = _context.SendAsync(
            client, HttpMethod.Post, "/api/v1/files", ownerId, content);
        try
        {
            await WaitUntilAsync(() => Names(TempRoot).Length == 1, "the temp file exists");
            SetDirectoryMode(TempRoot, mode);
            content.Release();
            using HttpResponseMessage response = await upload.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }
        finally
        {
            content.Release();
            RestoreDirectoryMode(TempRoot);
        }

        Assert.Single(Names(TempRoot));
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // The bytes can still be in the directory that is gone, for example on an unmounted volume.
    // Its marker is gone too, so the upload is only accepted directly after the last check of the markers.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TempFileInADirectoryThatDisappeared_IsCounted(bool isAfterTheLastCheck)
    {
        string moved = Path.Combine(_root, "moved");
        var probe = new UploadProbe(unnamedFiles: true, step =>
        {
            if (step == FlushDirectory)
            {
                Directory.Move(TempRoot, moved);
            }

            return Task.CompletedTask;
        });
        using WebApplicationFactory<Program> host =
            WithControlledGate(CreateHost(probe), out Func<ControlledStorageGate> gate);
        using HttpClient client = _context.CreateClient(host);
        gate().IsBypassed = isAfterTheLastCheck;
        Guid ownerId = await _context.CreateOwnerAsync();

        using HttpResponseMessage response = await _context.UploadAsync(client, ownerId, _pdf);

        if (isAfterTheLastCheck)
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(StorageIdentityGate.ErrorCode, await ReadProblemCodeAsync(response));
            Assert.Empty(Names(QuarantineRoot));
            Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        }

        Assert.Single(Names(moved));
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // ------------------------------------------------------------------ replaced entries

    // Another file takes the name while the body is still received. The upload is validated and
    // stored from the file it created, and the other file is neither read nor removed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TempFileReplacedBeforeItsValidation_IsNotUsed_AndTheOtherFileIsKept(bool receivedIsValid)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        byte[] other = [.. "other"u8];
        byte[] received = receivedIsValid ? _pdf : [.. other, .. _pdf];
        using WebApplicationFactory<Program> host = CreateHost(probe: null);
        using HttpClient client = _context.CreateClient(host);
        MultipartBody body = MultipartBody.Create(received);
        GatedContent content = body.ToGatedContent(body.FileStart + (Size / 2));
        Guid ownerId = await _context.CreateOwnerAsync();
        Task<HttpResponseMessage> upload = _context.SendAsync(
            client, HttpMethod.Post, "/api/v1/files", ownerId, content);
        string tempFile;
        byte[] replacement = receivedIsValid ? other : _pdf;
        try
        {
            await WaitUntilAsync(() => Names(TempRoot).Length == 1, "the temp file exists");
            tempFile = Names(TempRoot)[0];
            await WaitUntilAsync(() => CountOpenHandles(tempFile) == 2, "the temp file is open for reading");
            File.Delete(tempFile);
            File.WriteAllBytes(tempFile, replacement);
        }
        finally
        {
            content.Release();
        }

        using HttpResponseMessage response = await upload.WaitAsync(TimeSpan.FromSeconds(30));

        if (receivedIsValid)
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(_pdf, File.ReadAllBytes(Assert.Single(Names(QuarantineRoot))));
        }
        else
        {
            Assert.Equal("INVALID_FILE_SIGNATURE", await ReadProblemCodeAsync(response));
            Assert.Empty(Names(QuarantineRoot));
        }

        Assert.Equal([tempFile], Names(TempRoot));
        Assert.Equal(replacement, File.ReadAllBytes(tempFile));
        // The upload cannot know whether its own file still has another name.
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
        AssertLogged("The name of a temporary upload file belongs to another file");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuarantineEntryReplacedBeforeTheCleanup_IsKept_AndCounted(bool unnamedFiles)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string moved = Path.Combine(_root, "moved");
        string entry = string.Empty;
        var probe = new UploadProbe(unnamedFiles, step =>
        {
            if (step != FlushDirectory)
            {
                return Task.CompletedTask;
            }

            entry = Assert.Single(Names(QuarantineRoot));
            File.Move(entry, moved);
            File.WriteAllText(entry, "other");
            throw FlushFailure(5);
        });
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response =
            await _context.UploadAsync(client, await _context.CreateOwnerAsync(), _pdf);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal([entry], Names(QuarantineRoot));
        Assert.Equal("other", File.ReadAllText(entry));
        Assert.Equal(_pdf, File.ReadAllBytes(moved));
        Assert.Empty(Names(TempRoot));
        // The bytes of the upload, which still exist here.
        Assert.Equal(Size, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, await CountRecordsAsync());
        AssertLogged("in quarantine belongs to another file");
    }

    // As before, an area can be a link to a directory on another disk.
    [Fact]
    public async Task TempDirectoryThatIsALink_LeavesNothing()
    {
        string target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(TempRoot, target);
        using WebApplicationFactory<Program> host = CreateHost(probe: null);
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response =
            await _context.UploadAsync(client, await _context.CreateOwnerAsync(), _pdf);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(Names(target));
        AssertNothingReservedOrUncharged(host);
    }

    // ------------------------------------------------------------------ stopped process

    public static TheoryData<UploadLayout, string> Interruptions()
    {
        var data = new TheoryData<UploadLayout, string>();
        foreach (UploadLayout layout in new[] { UploadLayout.OneFilesystem, UploadLayout.NoUnnamedFiles })
        {
            foreach (string step in new[] { FlushData, Insert, FlushDirectory, Commit, Committed })
            {
                data.Add(layout, step);
            }
        }

        return data;
    }

    // Takes the storage areas away at one point, exactly as they are then, and lets the upload
    // fail. That is what a killed process leaves: no cleanup reaches the files. A new host then
    // starts on them.
    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task InterruptedUpload_LeavesOnlyWhatStorageMaintenanceHandles(
        UploadLayout layout,
        string interruptedAt)
    {
        Assert.True(TryUse(layout));
        string crashed = Path.Combine(_factory.StorageRootPath, $"upload-{Guid.NewGuid():N}");
        _directories.Add(crashed);
        Directory.CreateDirectory(crashed);
        var probe = new UploadProbe(layout != UploadLayout.NoUnnamedFiles, step =>
        {
            if (step != interruptedAt)
            {
                return Task.CompletedTask;
            }

            foreach (string area in new[] { "temp", "quarantine" })
            {
                Directory.Move(Path.Combine(_root, area), Path.Combine(crashed, area));
                Directory.CreateDirectory(Path.Combine(_root, area));
            }

            throw new ProcessKilled();
        });
        Guid ownerId = await _context.CreateOwnerAsync();
        using (WebApplicationFactory<Program> host = CreateHost(probe))
        {
            using HttpClient client = _context.CreateClient(host);
            using HttpResponseMessage response = await _context.UploadAsync(client, ownerId, _pdf);
            Assert.True(interruptedAt == Committed || response.StatusCode == HttpStatusCode.InternalServerError);
        }

        string[] temp = Names(Path.Combine(crashed, "temp"));
        string[] quarantined = Names(Path.Combine(crashed, "quarantine"));
        bool named = interruptedAt is FlushDirectory or Commit or Committed
            || (interruptedAt == FlushData && layout == UploadLayout.NoUnnamedFiles);
        bool committed = interruptedAt == Committed;
        Assert.Equal(interruptedAt is Commit or Committed ? 0 : 1, temp.Length);
        Assert.Equal(named ? 1 : 0, quarantined.Length);
        Assert.Equal(committed ? 1 : 0, await CountRecordsAsync());
        Assert.Equal(committed ? Size : 0, await _context.GetChargedBytesAsync(ownerId));
        Array.ForEach([.. temp, .. quarantined], path => SetAge(path, Old));

        using WebApplicationFactory<Program> restarted = CreateHost(probe: null, crashed);
        Assert.Equal(
            (temp.Length + (committed ? 0 : quarantined.Length)) * Size,
            await MeasureUnchargedAsync(restarted));
        StorageMaintenanceReport report = await _context.EnforceAsync(services: restarted.Services);

        Assert.Equal(temp.Length, report.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(named && !committed ? 1 : 0, report.Resolved(StorageFinding.OrphanedFile));
        // Among others a file with two names, which maintenance never removes.
        Assert.Equal(0, report.Detected(StorageFinding.UnverifiableEntry));
        Assert.Empty(Names(Path.Combine(crashed, "temp")));
        Assert.Equal(committed ? quarantined : [], Names(Path.Combine(crashed, "quarantine")));
        if (committed)
        {
            Assert.Equal(_pdf, File.ReadAllBytes(quarantined[0]));
        }
    }

    // ------------------------------------------------------------------ existing entries

    [Theory]
    [InlineData(UploadLayout.OneFilesystem, "file")]
    [InlineData(UploadLayout.OneFilesystem, "link")]
    [InlineData(UploadLayout.OneFilesystem, "fifo")]
    [InlineData(UploadLayout.TwoFilesystems, "file")]
    [InlineData(UploadLayout.TwoFilesystems, "link")]
    [InlineData(UploadLayout.TwoFilesystems, "fifo")]
    [InlineData(UploadLayout.NoUnnamedFiles, "file")]
    [InlineData(UploadLayout.NoUnnamedFiles, "link")]
    [InlineData(UploadLayout.NoUnnamedFiles, "fifo")]
    public async Task EntryThatAppearsUnderTheGeneratedName_IsKept_AndTheUploadFails(
        UploadLayout layout,
        string kind)
    {
        if (!OperatingSystem.IsLinux() || !TryUse(layout))
        {
            return;
        }

        string target = Path.Combine(_root, "target");
        string? occupied = null;
        var probe = new UploadProbe(layout != UploadLayout.NoUnnamedFiles, _ => Task.CompletedTask)
        {
            // The name is known from here on, right before it is used.
            OnInserted = storageName =>
            {
                occupied = Path.Combine(QuarantineRoot, storageName);
                switch (kind)
                {
                    case "file":
                        File.WriteAllText(occupied, "other");
                        break;
                    case "link":
                        File.CreateSymbolicLink(occupied, target);
                        break;
                    default:
                        CreateFifo(occupied);
                        break;
                }
            }
        };
        using WebApplicationFactory<Program> host = CreateHost(probe);
        using HttpClient client = _context.CreateClient(host);

        using HttpResponseMessage response = await _context.UploadAsync(client, await _context.CreateOwnerAsync(), _pdf)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal([occupied!], Names(QuarantineRoot));
        Assert.False(File.Exists(target));
        if (kind == "file")
        {
            Assert.Equal("other", File.ReadAllText(occupied!));
        }

        Assert.Empty(Names(TempRoot));
        Assert.Equal(0, await CountRecordsAsync());
        // Not written by this upload, so not counted as its leftover either.
        AssertNothingReservedOrUncharged(host);
    }

    // ------------------------------------------------------------------ helpers

    // Returns false if this machine has no second filesystem to use. It is reached through a link,
    // because tests cannot mount.
    private bool TryUse(UploadLayout layout)
    {
        if (layout != UploadLayout.TwoFilesystems)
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

    private WebApplicationFactory<Program> CreateHost(UploadProbe? probe, string? root = null)
    {
        MarkStorage(_factory, root ?? _root);
        return _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:RootPath"] = root ?? _root,
                    ["StorageCapacity:MinimumFreeBytes"] = (10 * 1024 * 1024).ToString(),
                    ["StorageCapacity:MaximumTotalBytes"] = (1024 * 1024 * 1024).ToString()
                }));
            if (probe is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<StorageDisk>(probe.Disk);
                    services.ConfigureDbContext<FileSentryDbContext>(options =>
                        options.AddInterceptors(probe.Commands, probe.Transactions));
                });
            }
        });
    }

    // What the application throws for a failed flush. EINVAL comes from a real flush, of a file that
    // the kernel cannot flush.
    private static Exception FlushFailure(int error)
    {
        if (error != Einval)
        {
            return new StorageFlushException(error);
        }

        using SafeFileHandle handle = File.OpenHandle("/proc/self/status");
        return Assert.Throws<StorageFlushException>(() => StorageDisk.Default.Flush(handle));
    }

    // One message, without a path.
    private void AssertLogged(string message)
    {
        string logged = Assert.Single(
            _factory.LogMessages.Skip(_earlierLogMessages),
            candidate => candidate.Contains(message, StringComparison.Ordinal));
        Assert.DoesNotContain(_root, logged, StringComparison.Ordinal);
        Assert.DoesNotContain(".quarantine", logged, StringComparison.Ordinal);
    }

    private static string[] Names(string root) => StoredEntries(root);

    private static StorageCapacityGuard Guard(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<StorageCapacityGuard>();

    private static void AssertNothingReservedOrUncharged(WebApplicationFactory<Program> host)
    {
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
    }

    // Asks for one upload's space, which measures the uncharged bytes the first time.
    private static async Task<long> MeasureUnchargedAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        using StorageCapacityGuard.Reservation reservation = await scope.ServiceProvider
            .GetRequiredService<StorageCapacityService>()
            .ReserveUploadAsync("correlation", default);
        return Guard(host).Uncharged.CurrentBytes;
    }

    private async Task<long> CountRecordsAsync()
    {
        await using DatabaseSession session = await _context.OpenSessionAsync();
        return await CountRecordsAsync(session);
    }

    private static Task<long> CountRecordsAsync(DatabaseSession session) =>
        session.ScalarAsync<long>("""SELECT count(*) FROM "FileRecords" """);

    private sealed class ProcessKilled : Exception;

    // Reports each step of an upload in the order in which the application reaches it. The steps
    // of the disk come from the real flushes, so a flush that is left out is not reported.
    private sealed class UploadProbe
    {
        private readonly Func<string, Task> _onStep;
        private readonly ConcurrentQueue<Exception> _failures = new();

        public UploadProbe(bool unnamedFiles, Func<string, Task> onStep)
        {
            _onStep = onStep;
            Disk = new ObservedDisk(this, unnamedFiles);
            Commands = new InsertObserver(this);
            Transactions = new CommitObserver(this);
        }

        public StorageDisk Disk { get; }

        public DbCommandInterceptor Commands { get; }

        public DbTransactionInterceptor Transactions { get; }

        public Func<SafeFileHandle>? CreateUnnamed { get; init; }

        public SafeFileHandle? Unnamed { get; private set; }

        public Action<string>? OnInserted { get; init; }

        // Assertions inside the application would otherwise only show up as a failed upload.
        public void AssertNoFailures() => Assert.Empty(_failures);

        private async Task ReachAsync(string step)
        {
            try
            {
                await _onStep(step);
            }
            catch (Exception exception)
            {
                _failures.Enqueue(exception);
                throw;
            }
        }

        private sealed class ObservedDisk(UploadProbe probe, bool unnamedFiles) : StorageDisk
        {
            // The tests need a filesystem that supports them, unless they turn them off.
            public override SafeFileHandle? TryCreateUnnamedFile(string directory) =>
                probe.Unnamed = !unnamedFiles
                    ? null
                    : probe.CreateUnnamed?.Invoke()
                        ?? base.TryCreateUnnamedFile(directory)
                        ?? throw new NotSupportedException();

            public override void Flush(SafeFileHandle handle)
            {
                base.Flush(handle);
                bool isDirectory = Directory.Exists($"/proc/self/fd/{handle.DangerousGetHandle()}");
                Task.Run(() => probe.ReachAsync(isDirectory ? FlushDirectory : FlushData))
                    .GetAwaiter()
                    .GetResult();
            }
        }

        private sealed class InsertObserver(UploadProbe probe) : DbCommandInterceptor
        {
            public override async ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command,
                CommandExecutedEventData eventData,
                DbDataReader result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("INSERT INTO \"FileRecords\"", StringComparison.Ordinal))
                {
                    await probe.ReachAsync(Insert);
                    probe.OnInserted?.Invoke(eventData.Context!.ChangeTracker
                        .Entries<FileRecord>()
                        .Single()
                        .Entity
                        .StorageName);
                }

                return result;
            }
        }

        private sealed class CommitObserver(UploadProbe probe) : DbTransactionInterceptor
        {
            public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
                DbTransaction transaction,
                TransactionEventData eventData,
                InterceptionResult result,
                CancellationToken cancellationToken = default)
            {
                if (CommitFaultInterceptor.FindUploadFileId(eventData.Context) is not null)
                {
                    await probe.ReachAsync(Commit);
                }

                return result;
            }

            public override async Task TransactionCommittedAsync(
                DbTransaction transaction,
                TransactionEndEventData eventData,
                CancellationToken cancellationToken = default)
            {
                if (CommitFaultInterceptor.FindUploadFileId(eventData.Context) is not null)
                {
                    await probe.ReachAsync(Committed);
                }
            }
        }
    }
}
