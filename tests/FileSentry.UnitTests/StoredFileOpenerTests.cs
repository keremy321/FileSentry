using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.UnitTests;

public sealed class StoredFileOpenerTests : IDisposable
{
    // Long enough for a loaded machine; an open that waits for a FIFO writer never returns.
    private static readonly TimeSpan BlockingLimit = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-opener-tests",
        Guid.NewGuid().ToString("N"));

    public StoredFileOpenerTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 0)]
    [InlineData(200_000, 0)]
    [InlineData(200_000, 4096)]
    public async Task RegularFile_StreamsItsContent_AndReleasesTheHandle(int length, int bufferSize)
    {
        byte[] bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        string path = CreateFile("regular.bin", bytes);

        StoredFileStatus status = StoredFileOpener.TryOpenRead(path, length, bufferSize, out FileStream? content);

        Assert.Equal(StoredFileStatus.Available, status);
        Assert.NotNull(content);
        SafeFileHandle handle = content.SafeFileHandle;
        await using (content)
        {
            Assert.True(content.CanRead);
            Assert.True(content.CanSeek);
            Assert.False(content.CanWrite);
            Assert.Equal(length, content.Length);
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
            content.Position = length / 2;
            copy.SetLength(0);
            await content.CopyToAsync(copy);
            Assert.Equal(bytes[(length / 2)..], copy.ToArray());
        }

        Assert.True(handle.IsClosed);
    }

    [Fact]
    public async Task OpenedStream_HonorsCancellation()
    {
        string path = CreateFile("regular.bin", new byte[100]);
        StoredFileOpener.TryOpenRead(path, 100, 0, out FileStream? content);
        await using (content)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await content!.ReadExactlyAsync(new byte[10], new CancellationToken(canceled: true)));
        }
    }

    [Fact]
    public void OpenedStream_KeepsReadingTheFileThatWasChecked()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = CreateFile("regular.bin", [1, 2, 3]);
        StoredFileOpener.TryOpenRead(path, 3, 0, out FileStream? content);
        using (content)
        {
            File.Move(CreateFile("replacement.bin", [7, 8, 9]), path, overwrite: true);

            byte[] read = new byte[3];
            content!.ReadExactly(read);
            Assert.Equal([1, 2, 3], read);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(0)]
    public void OtherSize_IsUnexpectedSize(long expected)
    {
        AssertRejected(StoredFileStatus.UnexpectedSize, CreateFile("regular.bin", new byte[5]), expected);
    }

    [Fact]
    public void MissingFile_IsMissing()
    {
        AssertRejected(StoredFileStatus.Missing, Path.Combine(_root, "missing.bin"), 5);
    }

    [Fact]
    public void MissingStorageArea_IsUnreadable()
    {
        AssertRejected(
            StoredFileStatus.Unreadable,
            Path.Combine(_root, "missing-directory", "file.bin"),
            5);
    }

    [Fact]
    public void Directory_IsUnsafe()
    {
        string path = Path.Combine(_root, "directory");
        Directory.CreateDirectory(path);

        AssertRejected(StoredFileStatus.Unsafe, path, 4096);
    }

    [Fact]
    public void SymbolicLinks_AreUnsafe_EvenWhenTheTargetFits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string link = Path.Combine(_root, "link.bin");
        File.CreateSymbolicLink(link, CreateFile("target.bin", new byte[5]));
        string dangling = Path.Combine(_root, "dangling.bin");
        File.CreateSymbolicLink(dangling, Path.Combine(_root, "does-not-exist.bin"));

        AssertRejected(StoredFileStatus.Unsafe, link, 5);
        AssertRejected(StoredFileStatus.Unsafe, dangling, 5);
    }

    [Fact]
    public void HardLinkedFile_IsUnsafe_UntilTheOtherNameIsGone()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = CreateFile("original.bin", new byte[5]);
        string other = Path.Combine(_root, "other.bin");
        Assert.Equal(0, MakeHardLink(path, other));

        AssertRejected(StoredFileStatus.Unsafe, path, 5);
        AssertRejected(StoredFileStatus.Unsafe, other, 5);

        File.Delete(other);
        Assert.Equal(StoredFileStatus.Available, StoredFileOpener.Check(path, 5));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task Fifo_IsUnsafe_WithoutBlocking(long expectedSize)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = Path.Combine(_root, "pipe.bin");
        Assert.Equal(0, MakeFifo(path, 0x180));

        StoredFileStatus status = await Task
            .Run(() => StoredFileOpener.Check(path, expectedSize))
            .WaitAsync(BlockingLimit);

        Assert.Equal(StoredFileStatus.Unsafe, status);
    }

    [Fact]
    public void DeviceNodeAndSocket_AreUnsafe()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string socketPath = Path.Combine(_root, "s");
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));

        AssertRejected(StoredFileStatus.Unsafe, "/dev/null", 0);
        AssertRejected(StoredFileStatus.Unsafe, socketPath, 0);
    }

    [Fact]
    public void AccessDenied_IsUnreadable_NeverMissing()
    {
        if (!CanUsePosixPermissions())
        {
            return;
        }

        string file = CreateFile("locked.bin", new byte[5]);
        File.SetUnixFileMode(file, UnixFileMode.None);
        AssertRejected(StoredFileStatus.Unreadable, file, 5);

        string directory = Path.Combine(_root, "locked");
        Directory.CreateDirectory(directory);
        string inside = Path.Combine(directory, "inside.bin");
        File.WriteAllBytes(inside, new byte[5]);
        File.SetUnixFileMode(directory, UnixFileMode.None);
        try
        {
            AssertRejected(StoredFileStatus.Unreadable, inside, 5);
            AssertRejected(StoredFileStatus.Unreadable, Path.Combine(directory, "absent.bin"), 5);
        }
        finally
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void RejectedFiles_LeaveNoHandleOpen()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = CreateFile("regular.bin", new byte[5]);
        for (int attempt = 0; attempt < 50; attempt++)
        {
            Assert.Equal(StoredFileStatus.UnexpectedSize, StoredFileOpener.Check(path, 4));
            Assert.Equal(StoredFileStatus.Unsafe, StoredFileOpener.Check(_root, 4));
            Assert.Equal(StoredFileStatus.Available, StoredFileOpener.Check(path, 5));
        }

        Assert.DoesNotContain(
            Directory.EnumerateFileSystemEntries("/proc/self/fd"),
            descriptor => ReadLink(descriptor) is string target
                && target.StartsWith(_root, StringComparison.Ordinal));
    }

    // The path other platforms take, exercised here for the guarantees it does give.
    [Fact]
    public void PortableOpen_ClassifiesWithoutThrowing()
    {
        string file = CreateFile("regular.bin", new byte[5]);
        Assert.Equal(StoredFileStatus.Available, StoredFileOpener.OpenPortable(file, 5, out SafeFileHandle? handle));
        using (handle)
        {
            Assert.NotNull(handle);
        }

        AssertPortable(StoredFileStatus.UnexpectedSize, file, 4);
        AssertPortable(StoredFileStatus.Missing, Path.Combine(_root, "missing.bin"), 5);
        AssertPortable(StoredFileStatus.Unreadable, Path.Combine(_root, "missing", "file.bin"), 5);
        AssertPortable(StoredFileStatus.Unsafe, _root, 5);
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(_root, "link.bin");
            File.CreateSymbolicLink(link, file);
            AssertPortable(StoredFileStatus.Unsafe, link, 5);
        }

        if (CanUsePosixPermissions())
        {
            File.SetUnixFileMode(file, UnixFileMode.None);
            AssertPortable(StoredFileStatus.Unreadable, file, 5);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void AssertRejected(StoredFileStatus expected, string path, long expectedSize)
    {
        Assert.Equal(expected, StoredFileOpener.TryOpenRead(path, expectedSize, 0, out FileStream? content));
        Assert.Null(content);
        Assert.Equal(expected, StoredFileOpener.Check(path, expectedSize));
    }

    private static void AssertPortable(StoredFileStatus expected, string path, long expectedSize)
    {
        Assert.Equal(expected, StoredFileOpener.OpenPortable(path, expectedSize, out SafeFileHandle? handle));
        Assert.Null(handle);
    }

    private static string? ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (IOException)
        {
            // The descriptor was closed while enumerating.
            return null;
        }
    }

    private string CreateFile(string name, byte[] content)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    // POSIX permission bits do not restrict Windows ACLs or the root user.
    [UnsupportedOSPlatformGuard("windows")]
    private static bool CanUsePosixPermissions() =>
        !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MakeFifo(string path, uint mode);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int MakeHardLink(string existingPath, string newPath);
}
