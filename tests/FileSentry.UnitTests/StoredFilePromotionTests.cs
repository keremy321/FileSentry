using System.Security.Cryptography;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StoredFilePromotionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-promotion-tests",
        Guid.NewGuid().ToString("N"));
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(300_000);

    public StoredFilePromotionTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(OriginalPath, _content);
    }

    private string OriginalPath => Path.Combine(_root, "original");

    private string TemporaryPath => Path.Combine(_root, "temporary");

    private string FinalPath => Path.Combine(_root, "final");

    [Fact]
    public async Task Copy_GetsItsFinalNameOnlyWhenItIsComplete()
    {
        var finalNameExists = new List<(StoredFilePromotionStep, bool)>();

        Assert.True(await CopyAsync(step => finalNameExists.Add((step, File.Exists(FinalPath)))));

        Assert.Equal(
            [
                (StoredFilePromotionStep.Starting, false),
                (StoredFilePromotionStep.Copying, false),
                (StoredFilePromotionStep.Copying, false),
                (StoredFilePromotionStep.Copying, false),
                (StoredFilePromotionStep.Copied, false),
                (StoredFilePromotionStep.Publishing, false),
                (StoredFilePromotionStep.Published, true)
            ],
            finalNameExists);
        Assert.Equal(_content, File.ReadAllBytes(FinalPath));
        Assert.False(File.Exists(TemporaryPath));
        Assert.True(File.Exists(OriginalPath));
        Assert.Equal(StoredFileStatus.Available, StoredFileOpener.Check(FinalPath, _content.Length));
    }

    [Fact]
    public async Task Copy_OfOtherContent_IsNeverPublished()
    {
        _content[^1] ^= 1;

        await Assert.ThrowsAsync<IOException>(() => CopyAsync());

        Assert.Equal([OriginalPath], Directory.GetFileSystemEntries(_root));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Copy_OfAFileThatChangesItsSizeMeanwhile_IsNeverPublished(int change)
    {
        long written = 0;
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(step =>
        {
            if (step == StoredFilePromotionStep.Starting)
            {
                return;
            }

            using var file = new FileStream(OriginalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            file.SetLength(_content.Length + change);
            written = new FileInfo(TemporaryPath).Length;
        }));

        Assert.InRange(written, 1, _content.Length);
        Assert.Equal([OriginalPath], Directory.GetFileSystemEntries(_root));
    }

    // The entry appears after every check a caller could make.
    [Fact]
    public async Task Copy_NeverReplacesAnEntryWithTheFinalName()
    {
        Assert.False(await CopyAsync(step =>
        {
            if (step == StoredFilePromotionStep.Copied)
            {
                File.WriteAllText(FinalPath, "other");
            }
        }));

        Assert.Equal("other", File.ReadAllText(FinalPath));
        Assert.False(File.Exists(TemporaryPath));
    }

    [Fact]
    public async Task Copy_NeverWritesToAnEntryWithTheTemporaryName()
    {
        File.WriteAllText(TemporaryPath, "other");

        await Assert.ThrowsAsync<IOException>(() => CopyAsync());

        Assert.Equal("other", File.ReadAllText(TemporaryPath));
        Assert.False(File.Exists(FinalPath));
    }

    // The file lock keeps other promotions away, but not other programs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_WhoseTemporaryNameWasTaken_IsNotPublished_AndLeavesTheNewFile(bool replaced)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await Assert.ThrowsAsync<IOException>(() => CopyAsync(step =>
        {
            if (step == StoredFilePromotionStep.Copied)
            {
                File.Delete(TemporaryPath);
                if (replaced)
                {
                    File.WriteAllText(TemporaryPath, "new");
                }
            }
        }));

        Assert.False(File.Exists(FinalPath));
        Assert.Equal(replaced, File.Exists(TemporaryPath));
    }

    // Incomplete ones come from versions that copied directly to the final name.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200_000)]
    [InlineData(299_999)]
    [InlineData(300_000)]
    public async Task CopyOfAnEarlierAttempt_KeepsItsNameUntilTheNewCopyHasIt(int length)
    {
        File.WriteAllBytes(FinalPath, _content[..length]);
        using FileStream earlier = File.OpenRead(FinalPath);
        var lengths = new List<long>();

        Assert.True(await CopyAsync(step => lengths.Add(new FileInfo(FinalPath).Length)));

        Assert.Equal([.. Enumerable.Repeat<long>(length, 6), _content.Length], lengths);
        Assert.Equal(_content, File.ReadAllBytes(FinalPath));
        Assert.False(File.Exists(TemporaryPath));
        if (OperatingSystem.IsLinux())
        {
            Assert.False(StoredFilePromotion.IsOpenFile(FinalPath, earlier.SafeFileHandle));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(150_000)]
    [InlineData(199_999)]
    public async Task ShorterFileWithOtherContent_IsKept(int differentByte)
    {
        byte[] other = _content[..200_000];
        other[differentByte] ^= 1;
        File.WriteAllBytes(FinalPath, other);

        Assert.False(await CopyAsync());

        Assert.Equal(other, File.ReadAllBytes(FinalPath));
        Assert.False(File.Exists(TemporaryPath));
    }

    [Theory]
    [InlineData(300_000, false)]
    [InlineData(300_000, true)]
    [InlineData(200_000, false)]
    [InlineData(200_000, true)]
    public async Task CopyOfAnEarlierAttempt_IsKept_WhenTheOriginalLostItsName(int length, bool toAnotherFile)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        File.WriteAllBytes(FinalPath, _content[..length]);

        await Assert.ThrowsAsync<IOException>(() => CopyAsync(step =>
        {
            if (step == StoredFilePromotionStep.Publishing)
            {
                File.Delete(OriginalPath);
                if (toAnotherFile)
                {
                    File.WriteAllBytes(OriginalPath, _content);
                }
            }
        }));

        Assert.Equal(_content[..length], File.ReadAllBytes(FinalPath));
        Assert.Equal(toAnotherFile, File.Exists(OriginalPath));
        Assert.False(File.Exists(TemporaryPath));
    }

    [Fact]
    public void Remove_KeepsAFileThatReplacedTheOpenOne()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using FileStream opened = File.OpenRead(OriginalPath);
        File.Delete(OriginalPath);
        // Gone already, which is what the caller wants.
        Assert.True(StoredFilePromotion.TryRemove(OriginalPath, opened.SafeFileHandle, _content.Length));
        File.WriteAllBytes(OriginalPath, _content);

        Assert.False(StoredFilePromotion.TryRemove(OriginalPath, opened.SafeFileHandle, _content.Length));

        Assert.True(File.Exists(OriginalPath));
    }

    // Interrupted after the copy got its final name.
    [Fact]
    public async Task TemporaryCopy_ThatWasPublishedMeanwhile_LosesOnlyItsTemporaryName()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        File.WriteAllBytes(TemporaryPath, _content);
        using (FileStream copy = File.OpenRead(TemporaryPath))
        {
            Assert.True(StoredFilePromotion.TryLink(copy.SafeFileHandle, FinalPath));
        }

        Assert.True(await RemoveTemporaryAsync(OpenOriginal()));

        Assert.False(File.Exists(TemporaryPath));
        Assert.Equal(StoredFileStatus.Available, StoredFileOpener.Check(FinalPath, _content.Length));
        Assert.Equal(_content, File.ReadAllBytes(FinalPath));
    }

    [Fact]
    public async Task TemporaryCopy_ThatDisappearsWhileItIsCompared_CountsAsRemoved()
    {
        File.WriteAllBytes(TemporaryPath, _content);

        Assert.True(await RemoveTemporaryAsync(
            new ObservedStream(OriginalPath, () => File.Delete(TemporaryPath))));

        Assert.False(File.Exists(TemporaryPath));
        Assert.False(File.Exists(FinalPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemporaryEntry_ThatIsNotTheCopy_IsKept(bool replacedWhileCompared)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string other = Path.Combine(_root, "other");
        File.WriteAllBytes(other, _content);
        void PutOther() => File.Move(other, TemporaryPath, overwrite: true);
        if (replacedWhileCompared)
        {
            File.WriteAllBytes(TemporaryPath, _content);
        }
        else
        {
            // Two names, but the second one is not the final name of a promotion.
            using FileStream content = File.OpenRead(other);
            Assert.True(StoredFilePromotion.TryLink(content.SafeFileHandle, TemporaryPath));
        }

        Assert.False(await RemoveTemporaryAsync(
            new ObservedStream(OriginalPath, replacedWhileCompared ? PutOther : null)));

        Assert.Equal(_content, File.ReadAllBytes(TemporaryPath));
    }

    [Fact]
    public void FlushDirectory_AcceptsADirectory_AndReportsAMissingOneWithoutItsPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        StoredFilePromotion.FlushDirectory(_root, StorageDisk.Default);
        IOException exception = Assert.Throws<IOException>(
            () => StoredFilePromotion.FlushDirectory(Path.Combine(_root, "missing"), StorageDisk.Default));
        Assert.DoesNotContain(_root, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(31, true)]
    [InlineData(38, true)]
    [InlineData(95, true)]
    [InlineData(13, false)]
    [InlineData(17, false)]
    [InlineData(28, false)]
    public void MissingHardLinkSupport_IsRecognisedByItsErrorCode(int error, bool unsupported)
    {
        Assert.Equal(unsupported, StorageErrors.IsHardLinkUnsupported(error));
    }

    // EPERM, EIO, EACCES, ENOSPC, EROFS, and EDQUOT. Every other code keeps failing the promotion.
    [Fact]
    public void StorageErrors_AreRecognisedByTheirErrorCode()
    {
        int[] waiting = [1, 5, 13, 28, 30, 122];
        foreach (int error in Enumerable.Range(0, 200))
        {
            int? expected = waiting.Contains(error) ? error : null;
            var exception = new IOException("Simulated failure.", error);

            Assert.Equal(expected, StoredFilePromotion.GetStorageError(exception));
            Assert.Equal(
                expected,
                StoredFilePromotion.GetStorageError(new UnauthorizedAccessException("Simulated.", exception)));
        }
    }

    // EPERM is among the codes of this exception, but waiting does not add hard links.
    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(38)]
    [InlineData(95)]
    public void MissingHardLinks_AreNoStorageErrorToWaitFor(int error) =>
        Assert.Null(StoredFilePromotion.GetStorageError(new HardLinksNotSupportedException(error)));

    [Fact]
    public void ErrorsWithoutACode_AreNoStorageErrors()
    {
        Assert.Null(StoredFilePromotion.GetStorageError(new IOException("Other content.")));
        Assert.Null(StoredFilePromotion.GetStorageError(new FileNotFoundException()));
        Assert.Null(StoredFilePromotion.GetStorageError(new UnauthorizedAccessException()));
        Assert.Null(StoredFilePromotion.GetStorageError(new InvalidOperationException()));
    }

    // The exception that .NET really throws, not a simulated one.
    [Fact]
    public async Task CopyIntoADirectoryWithoutWritePermission_ReportsAStorageError()
    {
        if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        UnixFileMode mode = File.GetUnixFileMode(_root);
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => CopyAsync());

            Assert.Equal(13, StoredFilePromotion.GetStorageError(exception));
        }
        finally
        {
            File.SetUnixFileMode(_root, mode);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<bool> CopyAsync(StoredFilePromotionObserver? observer = null)
    {
        await using FileStream original = OpenOriginal();
        await using FileStream? copy = await StoredFilePromotion.TryCopyAsync(
            original,
            OriginalPath,
            TemporaryPath,
            FinalPath,
            _content.Length,
            Convert.ToHexString(SHA256.HashData(_content)),
            StorageDisk.Default,
            observer,
            CancellationToken.None);
        return copy is not null;
    }

    private async Task<bool> RemoveTemporaryAsync(FileStream complete)
    {
        await using FileStream original = complete;
        return await StoredFilePromotion.TryRemoveTemporaryCopyAsync(
            TemporaryPath,
            FinalPath,
            original,
            CancellationToken.None);
    }

    // Changes storage while the original is read, as another program could.
    private sealed class ObservedStream(string path, Action? onFirstRead)
        : FileStream(path, FileMode.Open, FileAccess.Read)
    {
        private Action? _onFirstRead = onFirstRead;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _onFirstRead, null)?.Invoke();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private FileStream OpenOriginal()
    {
        Assert.Equal(
            StoredFileStatus.Available,
            StoredFileOpener.TryOpenRead(OriginalPath, _content.Length, bufferSize: 0, out FileStream? opened));
        return opened!;
    }
}
