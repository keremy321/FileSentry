using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

// A flush of a stored file or of a storage area failed. The error code is errno, so a full disk is
// recognised as such. The message has no path, because it can reach a log.
public sealed class StorageFlushException(int error)
    : IOException("Stored data could not be flushed to disk.", error);

// The filesystem calls that decide whether stored files survive a power loss, and the file lock of a
// promotion. Tests register a subclass to record them, to let them fail, or to act like a
// filesystem without unnamed files.
public class StorageDisk
{
    public static StorageDisk Default { get; } = new();

    // Creates a file without a name in a directory. It disappears with its last handle, also when
    // the process is killed, so it never needs a cleanup. Returns null if that is not supported.
    public virtual SafeFileHandle? TryCreateUnnamedFile(string directory)
    {
        if (!OperatingSystem.IsLinux() || GetUnnamedFileFlags() is not int unnamed)
        {
            return null;
        }

        int descriptor;
        int error;
        do
        {
            descriptor = Open(
                directory,
                unnamed | OpenWriteOnly | StoredFileOpener.OpenCloseOnExec,
                NewFileMode);
            error = descriptor < 0 ? Marshal.GetLastPInvokeError() : 0;
        }
        while (error == StoredFileOpener.Eintr);

        if (descriptor >= 0)
        {
            return new SafeFileHandle(descriptor, ownsHandle: true);
        }

        // Without the path, because the message can reach a log.
        return StorageErrors.IsUnnamedFileUnsupported(error)
            ? null
            : throw new IOException("A file could not be created in quarantine.", error);
    }

    // Flushes an open file or directory. Returns only when the operating system reports the data as
    // written to disk, and otherwise throws a StorageFlushException. Never call it again for the
    // same file after a failure: Linux reports a write error once and may drop the data, so the
    // second call can succeed although the data is lost.
    //
    // The .NET flush is not used on Linux. It ignores the errors of filesystems that are read-only
    // or cannot flush, and repeats an interrupted call. Storage must therefore support fsync for
    // files and directories. Other platforms are not deployment targets and use the .NET flush.
    public virtual void Flush(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
        {
            Flush(handle, Fsync);
        }
        else
        {
            RandomAccess.FlushToDisk(handle);
        }
    }

    // Separate so that tests can replace the system call.
    internal static void Flush(SafeFileHandle handle, Func<SafeFileHandle, int> fsync)
    {
        if (fsync(handle) != 0)
        {
            throw new StorageFlushException(Marshal.GetLastPInvokeError());
        }
    }

    // Another open file has a conflicting lock.
    public const int LockIsHeld = 11;

    // Takes an exclusive file lock without waiting. It belongs to the open file and ends when that is
    // closed, also when the process is killed. Returns zero, or the errno if the lock was not taken.
    // Other platforms are not deployment targets and take no lock.
    public virtual int TryLock(SafeFileHandle handle) =>
        !OperatingSystem.IsLinux() || Flock(handle, LockExclusive | LockNonBlocking) == 0
            ? 0
            : Marshal.GetLastPInvokeError();

    // O_TMPFILE. It contains O_DIRECTORY, whose value differs between architectures. An unknown
    // architecture uses the named file instead.
    private static int? GetUnnamedFileFlags() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 or Architecture.S390x
            or Architecture.LoongArch64 or Architecture.RiscV64 => 0x410000,
        Architecture.Arm64 or Architecture.Arm or Architecture.Armv6
            or Architecture.Ppc64le => 0x404000,
        _ => null
    };

    private const int OpenWriteOnly = 0x1;
    private const int LockExclusive = 0x2;
    private const int LockNonBlocking = 0x4;

    // 0666, which the process umask reduces, as for the temp file.
    private const int NewFileMode = 0x1B6;

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Open(string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);
}
