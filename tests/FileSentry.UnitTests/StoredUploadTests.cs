using System.Security.Cryptography;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.UnitTests;

// Each case runs with a copy that has no name until it is complete, and with the variant for
// filesystems without such files.
public sealed class StoredUploadTests : IDisposable
{
    private const int Eio = 5;
    private const int Enospc = 28;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-upload-tests",
        Guid.NewGuid().ToString("N"));
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(300_000);

    public StoredUploadTests()
    {
        Directory.CreateDirectory(Quarantine);
        File.WriteAllBytes(TempPath, _content);
    }

    private string Quarantine => Path.Combine(_root, "quarantine");

    private string TempPath => Path.Combine(_root, "temp");

    private string FinalPath => Path.Combine(Quarantine, "final");

    [Fact]
    public async Task Copy_IsFlushedBeforeItHasAName_AndTheNameIsFlushedAfterwards()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var disk = new TestDisk();
        disk.OnFlush = handle => disk.Log.Add((
            StorageInspector.DescribeHandle(handle)!.Value,
            File.Exists(FinalPath)));
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, disk);

        await upload.PrepareAsync(default);

        (StorageEntryFacts Facts, bool Named) data = Assert.Single(disk.Log);
        Assert.Equal((true, 0u, _content.Length), (data.Facts.IsRegularFile, data.Facts.LinkCount, data.Facts.Length));
        Assert.Empty(Directory.GetFileSystemEntries(Quarantine));
        Assert.False(upload.CreatedEntry);

        await upload.PublishAsync(default);

        Assert.True(upload.CreatedEntry);
        Assert.Equal(2, disk.Log.Count);
        Assert.True(disk.Log[1].Facts.IsSameFile(StorageInspector.DescribeEntry(Quarantine)!.Value));
        Assert.True(disk.Log[1].Named);
        // The file that was flushed, with its only name.
        Assert.True(data.Facts.IsSameFile(StorageInspector.DescribeEntry(FinalPath)!.Value));
        AssertStored();
    }

    [Fact]
    public async Task WithoutUnnamedFiles_NothingIsWrittenBeforeTheNameIsAllowed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var disk = new TestDisk { SupportsUnnamedFiles = false };
        disk.OnFlush = handle => disk.Log.Add((
            StorageInspector.DescribeHandle(handle)!.Value,
            File.Exists(FinalPath)));
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, disk);

        await upload.PrepareAsync(default);

        Assert.Empty(disk.Log);
        Assert.Empty(Directory.GetFileSystemEntries(Quarantine));

        await upload.PublishAsync(default);

        Assert.Equal(2, disk.Log.Count);
        Assert.Equal(_content.Length, disk.Log[0].Facts.Length);
        Assert.True(disk.Log[0].Facts.IsSameFile(StorageInspector.DescribeEntry(FinalPath)!.Value));
        Assert.True(disk.Log[1].Facts.IsSameFile(StorageInspector.DescribeEntry(Quarantine)!.Value));
        AssertStored();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedFlush_IsNeverRepeated(bool unnamed)
    {
        // Counts the flushes of data and of the directory. A second one could succeed wrongly.
        foreach (int failing in new[] { 1, 2 })
        {
            var disk = new TestDisk { SupportsUnnamedFiles = unnamed };
            disk.OnFlush = _ =>
            {
                if (disk.Flushes == failing)
                {
                    throw new IOException("Simulated.", Eio);
                }
            };
            using FileStream temp = OpenTemp();
            using (StoredUpload upload = Create(temp, disk))
            {
                await Assert.ThrowsAsync<IOException>(() => StoreAsync(upload));

                // The caller removes what has a name.
                Assert.Equal(upload.CreatedEntry, File.Exists(FinalPath));
                Assert.Equal(!unnamed || failing == 2, upload.CreatedEntry);
            }

            Assert.Equal(failing, disk.Flushes);
            File.Delete(FinalPath);
        }
    }

    [Theory]
    [InlineData(true, "file")]
    [InlineData(true, "link")]
    [InlineData(true, "dangling-link")]
    [InlineData(true, "directory")]
    [InlineData(false, "file")]
    [InlineData(false, "link")]
    [InlineData(false, "dangling-link")]
    [InlineData(false, "directory")]
    public async Task ExistingEntry_IsNeverReplacedOrFollowed(bool unnamed, string kind)
    {
        string target = Path.Combine(_root, "target");
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, new TestDisk { SupportsUnnamedFiles = unnamed });
        await upload.PrepareAsync(default);
        // After the copy was written, so nothing can have checked for it earlier.
        switch (kind)
        {
            case "file":
                File.WriteAllText(FinalPath, "other");
                break;
            case "link":
                File.WriteAllText(target, "other");
                File.CreateSymbolicLink(FinalPath, target);
                break;
            case "dangling-link":
                File.CreateSymbolicLink(FinalPath, target);
                break;
            default:
                Directory.CreateDirectory(FinalPath);
                break;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => upload.PublishAsync(default));

        Assert.False(upload.CreatedEntry);
        Assert.Equal([FinalPath], Directory.GetFileSystemEntries(Quarantine));
        Assert.Equal(kind.EndsWith("link", StringComparison.Ordinal) ? target : null, new FileInfo(FinalPath).LinkTarget);
        Assert.Equal(kind == "link", File.Exists(target));
        if (kind is "file" or "link")
        {
            Assert.Equal("other", File.ReadAllText(FinalPath));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompetingCopies_GetTheNameOnce(bool unnamed)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        for (int round = 0; round < 50; round++)
        {
            var temps = new List<FileStream>();
            var uploads = new List<StoredUpload>();
            for (int index = 0; index < 4; index++)
            {
                temps.Add(OpenTemp());
                uploads.Add(Create(temps[^1], new TestDisk { SupportsUnnamedFiles = unnamed }));
                await uploads[^1].PrepareAsync(default);
            }

            using var start = new Barrier(uploads.Count);
            bool[] stored = await Task.WhenAll(uploads.Select(upload => Task.Factory.StartNew(
                () =>
                {
                    start.SignalAndWait();
                    try
                    {
                        upload.PublishAsync(default).GetAwaiter().GetResult();
                        return true;
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                },
                TaskCreationOptions.LongRunning)));

            Assert.Single(stored, true);
            Assert.Equal(stored, uploads.Select(upload => upload.CreatedEntry));
            uploads.ForEach(upload => upload.Dispose());
            temps.ForEach(temp => temp.Dispose());
            AssertStored();
            File.Delete(FinalPath);
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, -1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, -1)]
    public async Task TempFileThatChangedAfterItWasReceived_IsRejected(bool unnamed, int lengthChange)
    {
        var disk = new TestDisk { SupportsUnnamedFiles = unnamed };
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, disk);
        using (var changed = new FileStream(TempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            changed.SetLength(_content.Length + lengthChange);
            changed.WriteByte((byte)(_content[0] ^ 1));
        }

        await Assert.ThrowsAsync<IOException>(() => StoreAsync(upload));

        Assert.Equal(0, disk.Flushes);
        Assert.Equal(!unnamed, upload.CreatedEntry);
    }

    [Fact]
    public async Task ReplacedTempFile_DoesNotChangeWhatIsStored()
    {
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, new TestDisk());
        File.Delete(TempPath);
        File.WriteAllText(TempPath, "other");

        await StoreAsync(upload);

        AssertStored();
    }

    [Fact]
    public async Task CancelledCopy_LeavesNothing()
    {
        using FileStream temp = OpenTemp();
        using (StoredUpload upload = Create(temp, new TestDisk()))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => upload.PrepareAsync(new CancellationToken(canceled: true)));
            Assert.False(upload.CreatedEntry);
        }

        Assert.Empty(Directory.GetFileSystemEntries(Quarantine));
    }

    [Fact]
    public async Task FullDisk_IsReportedAsOutOfSpace()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // The kernel refuses every write to this device with the error of a full disk.
        var disk = new TestDisk
        {
            CreateUnnamed = () => File.OpenHandle("/dev/full", FileMode.Open, FileAccess.Write)
        };
        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, disk);

        IOException exception = await Assert.ThrowsAsync<IOException>(() => upload.PrepareAsync(default));

        Assert.True(StorageErrors.IsOutOfSpace(exception));
        Assert.Equal(Enospc, exception.HResult);
        Assert.Equal(0, disk.Flushes);
    }

    [Fact]
    public async Task StoredFile_HasThePermissionsOfAnOrdinaryNewFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, new TestDisk());

        await StoreAsync(upload);

        Assert.Equal(File.GetUnixFileMode(TempPath), File.GetUnixFileMode(FinalPath));
    }

    // EISDIR and EOPNOTSUPP select the named copy. EIO, EACCES, ENOENT, ENOTDIR, EINVAL, ENOSPC,
    // EROFS, and EDQUOT must reject the upload instead.
    [Theory]
    [InlineData(21, true)]
    [InlineData(95, true)]
    [InlineData(5, false)]
    [InlineData(13, false)]
    [InlineData(2, false)]
    [InlineData(20, false)]
    [InlineData(22, false)]
    [InlineData(28, false)]
    [InlineData(30, false)]
    [InlineData(122, false)]
    public void MissingSupportForUnnamedFiles_IsRecognisedByItsErrorCode(int error, bool unsupported) =>
        Assert.Equal(unsupported, StorageErrors.IsUnnamedFileUnsupported(error));

    [Fact]
    public void FilesystemWithoutUnnamedFiles_IsRecognised()
    {
        // The filesystem of POSIX message queues has none and is writable for everybody.
        const string queues = "/dev/mqueue";
        if (!OperatingSystem.IsLinux() || !Directory.Exists(queues))
        {
            return;
        }

        Assert.Null(new StorageDisk().TryCreateUnnamedFile(queues));
    }

    // The entry is replaced before the cleanup of a failed upload. Only the upload's own file may be
    // removed, also when the other one has the same content.
    [Theory]
    [InlineData(true, "own")]
    [InlineData(true, "other")]
    [InlineData(true, "gone")]
    [InlineData(false, "own")]
    [InlineData(false, "other")]
    [InlineData(false, "gone")]
    public async Task Cleanup_RemovesOnlyTheEntryOfTheUpload(bool unnamed, string entry)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using FileStream temp = OpenTemp();
        using StoredUpload upload = Create(temp, new TestDisk { SupportsUnnamedFiles = unnamed });
        await StoreAsync(upload);
        string moved = Path.Combine(_root, "moved");
        if (entry != "own")
        {
            File.Move(FinalPath, moved);
        }

        if (entry == "other")
        {
            File.WriteAllBytes(FinalPath, _content);
        }

        Assert.Equal(entry != "other", upload.TryRemoveEntry());

        Assert.Equal(entry == "other", File.Exists(FinalPath));
        Assert.Equal(entry != "own", File.Exists(moved));
    }

    [Fact]
    public void MissingDirectory_IsReportedWithoutItsPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string missing = Path.Combine(_root, "missing");

        IOException exception = Assert.Throws<IOException>(
            () => new StorageDisk().TryCreateUnnamedFile(missing));

        Assert.DoesNotContain(missing, exception.ToString(), StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private FileStream OpenTemp() => new(
        TempPath,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        bufferSize: 0);

    private StoredUpload Create(FileStream temp, StorageDisk disk) => new(
        FinalPath,
        temp,
        _content.Length,
        Convert.ToHexString(SHA256.HashData(_content)),
        disk);

    private static async Task StoreAsync(StoredUpload upload)
    {
        await upload.PrepareAsync(default);
        await upload.PublishAsync(default);
    }

    private void AssertStored()
    {
        Assert.Equal([FinalPath], Directory.GetFileSystemEntries(Quarantine));
        Assert.Equal(_content, File.ReadAllBytes(FinalPath));
        Assert.Equal(StoredFileStatus.Available, StoredFileOpener.Check(FinalPath, _content.Length));
    }

    private sealed class TestDisk : StorageDisk
    {
        public bool SupportsUnnamedFiles { get; init; } = true;

        public Func<SafeFileHandle>? CreateUnnamed { get; init; }

        public Action<SafeFileHandle>? OnFlush { get; set; }

        public int Flushes { get; private set; }

        public List<(StorageEntryFacts Facts, bool Named)> Log { get; } = [];

        public override SafeFileHandle? TryCreateUnnamedFile(string directory) =>
            !SupportsUnnamedFiles
                ? null
                : CreateUnnamed is null ? base.TryCreateUnnamedFile(directory) : CreateUnnamed();

        public override void Flush(SafeFileHandle handle)
        {
            Flushes++;
            OnFlush?.Invoke(handle);
            base.Flush(handle);
        }
    }
}
