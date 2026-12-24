using System.IO.Pipes;
using System.Runtime.InteropServices;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.UnitTests;

public sealed class StorageDiskTests
{
    private const int Ebadf = 9;
    private const int Einval = 22;

    // The kernel cannot flush any of these and says so. The .NET flush hides that for the first two.
    [Theory]
    [InlineData("pipe", Einval)]
    [InlineData("proc", Einval)]
    [InlineData("path-only", Ebadf)]
    public void Flush_ReportsTheErrorOfTheKernel(string kind, int error)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const int openPathOnly = 0x200000;
        using var pipe = new AnonymousPipeServerStream();
        using SafeFileHandle handle = kind switch
        {
            "pipe" => new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(), ownsHandle: false),
            "proc" => File.OpenHandle("/proc/self/status"),
            _ => new SafeFileHandle(StoredFileOpener.Open("/proc/self/status", openPathOnly), ownsHandle: true)
        };
        Assert.False(handle.IsInvalid);
        if (error == Einval)
        {
            RandomAccess.FlushToDisk(handle);
        }

        AssertReported(error, Assert.Throws<StorageFlushException>(() => StorageDisk.Default.Flush(handle)));
    }

    // EINTR, EIO, EINVAL, ENOSPC, EROFS, ENOTSUP, EDQUOT. A second call would succeed, so a repeated
    // one would hide the failure.
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(22)]
    [InlineData(28)]
    [InlineData(30)]
    [InlineData(95)]
    [InlineData(122)]
    public void Flush_FailsOnEveryError_AfterOneCall(int error)
    {
        using var handle = new SafeFileHandle();
        int calls = 0;

        StorageFlushException exception = Assert.Throws<StorageFlushException>(() => StorageDisk.Flush(
            handle,
            flushed =>
            {
                Assert.Same(handle, flushed);
                Marshal.SetLastPInvokeError(error);
                return ++calls == 1 ? -1 : 0;
            }));

        Assert.Equal(1, calls);
        AssertReported(error, exception);
    }

    [Fact]
    public void Flush_CallsTheKernelOnce_WhenItSucceeds()
    {
        using var handle = new SafeFileHandle();
        int calls = 0;

        StorageDisk.Flush(handle, _ =>
        {
            // Left by an earlier call. Only the result counts.
            Marshal.SetLastPInvokeError(5);
            calls++;
            return 0;
        });

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Lock_ExcludesEveryOtherOpenFile_UntilItsFileIsClosed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = Path.GetTempFileName();
        try
        {
            using SafeFileHandle other = OpenRead(path);
            using (SafeFileHandle holder = OpenRead(path))
            {
                Assert.Equal(0, StorageDisk.Default.TryLock(holder));
                Assert.Equal(StorageDisk.LockIsHeld, StorageDisk.Default.TryLock(other));
                Assert.Throws<IOException>(() => File.ReadAllBytes(path));
            }

            Assert.Equal(0, StorageDisk.Default.TryLock(other));
        }
        finally
        {
            File.Delete(path);
        }

        // As the application opens stored files.
        static SafeFileHandle OpenRead(string path) =>
            new(StoredFileOpener.Open(path, StoredFileOpener.OpenCloseOnExec), ownsHandle: true);
    }

    // The lock belongs to the open file, so a child process that inherited it would keep the lock
    // after the promotion has ended.
    [Fact]
    public void LockedFile_IsNotInheritedByChildProcesses()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = Path.GetTempFileName();
        try
        {
            Assert.Equal(
                StoredFileStatus.Available,
                StoredFileOpener.TryOpenRead(path, 0, bufferSize: 0, out FileStream? opened));
            using FileStream file = opened!;
            Assert.Equal(0, StorageDisk.Default.TryLock(file.SafeFileHandle));

            string flags = File.ReadLines($"/proc/self/fdinfo/{file.SafeFileHandle.DangerousGetHandle()}")
                .Single(line => line.StartsWith("flags:", StringComparison.Ordinal));
            int value = Convert.ToInt32(flags["flags:".Length..].Trim(), fromBase: 8);

            Assert.NotEqual(0, value & StoredFileOpener.OpenCloseOnExec);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Lock_ReportsAnotherErrorOfTheKernel()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const int openPathOnly = 0x200000;
        using var handle = new SafeFileHandle(
            StoredFileOpener.Open("/proc/self/status", openPathOnly), ownsHandle: true);

        Assert.Equal(Ebadf, StorageDisk.Default.TryLock(handle));
    }

    [Fact]
    public void Flush_AcceptsAFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
            StorageDisk.Default.Flush(handle);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void AssertReported(int error, StorageFlushException exception)
    {
        Assert.Equal(error, exception.HResult);
        Assert.Equal(error is 28 or 122, StorageErrors.IsOutOfSpace(exception));
        Assert.Equal("Stored data could not be flushed to disk.", exception.Message);
    }
}
