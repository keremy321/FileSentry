using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

public enum StoredFileStatus
{
    // A readable, regular, single-link file of the expected size.
    Available = 0,

    // Confirmed: the storage area exists and holds no entry with this name.
    Missing = 1,

    // Access denied, an I/O error, a missing storage area, or a file that vanished while it was
    // being opened. The bytes may still exist, so this must never be treated as Missing.
    Unreadable = 2,

    // A symbolic link, hard-linked file, directory, FIFO, socket, or device node.
    Unsafe = 3,

    UnexpectedSize = 4
}

// The one way to open stored bytes for scanning, promotion, and download. It applies the rules
// storage maintenance uses, but to the opened handle, so replacing the entry after a check
// cannot change what is read.
//
// On Linux the open neither follows a symbolic link in the last path component nor waits for the
// other end of a FIFO. Links above the file are followed. Other platforms are not deployment
// targets. As in storage maintenance they get weaker checks: links and directories are rejected
// by path before the open, hard links are not detected, and a FIFO can block.
//
// Failures are returned instead of thrown, because filesystem exceptions carry storage paths.
public static class StoredFileOpener
{
    // The stream reads the opened file, and disposing it closes the handle. Its asynchronous
    // reads run on the thread pool, as for every file stream on Linux. Unlike File.Open, the
    // Linux open takes no advisory lock, so reading a file never delays its promotion, which locks
    // the original itself.
    //
    // Without an expected size, a file of any size is available.
    public static StoredFileStatus TryOpenRead(
        string path,
        long? expectedSizeBytes,
        int bufferSize,
        out FileStream? content)
    {
        content = null;
        StoredFileStatus status = OperatingSystem.IsLinux()
            ? OpenLinux(path, expectedSizeBytes, out SafeFileHandle? handle)
            : OpenPortable(path, expectedSizeBytes, out handle);
        if (handle is null)
        {
            return status;
        }

        try
        {
            content = new FileStream(handle, FileAccess.Read, bufferSize, handle.IsAsync);
            return StoredFileStatus.Available;
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            handle.Dispose();
            return StoredFileStatus.Unreadable;
        }
    }

    // Opens the file and closes it again, so it reports exactly what TryOpenRead would.
    public static StoredFileStatus Check(string path, long expectedSizeBytes)
    {
        StoredFileStatus status = TryOpenRead(
            path,
            expectedSizeBytes,
            bufferSize: 0,
            out FileStream? content);
        content?.Dispose();
        return status;
    }

    private static StoredFileStatus OpenLinux(
        string path,
        long? expectedSizeBytes,
        out SafeFileHandle? handle)
    {
        handle = null;
        if (GetNoFollowFlag() is not int noFollow)
        {
            return StoredFileStatus.Unreadable;
        }

        int descriptor;
        int error;
        do
        {
            descriptor = Open(path, noFollow | OpenNonBlocking | OpenCloseOnExec | OpenNoControllingTerminal);
            error = descriptor < 0 ? Marshal.GetLastPInvokeError() : 0;
        }
        while (error == Eintr);

        if (descriptor < 0)
        {
            return error switch
            {
                Enoent => IsParentPresent(path) ? StoredFileStatus.Missing : StoredFileStatus.Unreadable,
                // A symbolic link, or a socket or device node that cannot be opened.
                Eloop or Enxio or Enodev => StoredFileStatus.Unsafe,
                _ => StoredFileStatus.Unreadable
            };
        }

        var opened = new SafeFileHandle(descriptor, ownsHandle: true);
        StoredFileStatus status = StorageInspector.DescribeHandle(opened) switch
        {
            null => StoredFileStatus.Unreadable,
            { IsRegularFile: false } => StoredFileStatus.Unsafe,
            // Removed or replaced since it was opened.
            { LinkCount: 0 } => StoredFileStatus.Unreadable,
            { LinkCount: > 1 } => StoredFileStatus.Unsafe,
            { Length: long length } when length != (expectedSizeBytes ?? length) => StoredFileStatus.UnexpectedSize,
            _ => StoredFileStatus.Available
        };
        if (status != StoredFileStatus.Available)
        {
            opened.Dispose();
            return status;
        }

        handle = opened;
        return status;
    }

    internal static StoredFileStatus OpenPortable(
        string path,
        long? expectedSizeBytes,
        out SafeFileHandle? handle)
    {
        handle = null;
        SafeFileHandle? opened = null;
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)
                || attributes.HasFlag(FileAttributes.Directory))
            {
                return StoredFileStatus.Unsafe;
            }

            opened = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = RandomAccess.GetLength(opened);
            if (length != (expectedSizeBytes ?? length))
            {
                return StoredFileStatus.UnexpectedSize;
            }

            handle = opened;
            opened = null;
            return StoredFileStatus.Available;
        }
        catch (FileNotFoundException)
        {
            return StoredFileStatus.Missing;
        }
        catch (NotSupportedException)
        {
            // Not seekable, so not a regular file.
            return StoredFileStatus.Unsafe;
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            // Includes DirectoryNotFoundException: a missing storage area proves nothing.
            return StoredFileStatus.Unreadable;
        }
        finally
        {
            opened?.Dispose();
        }
    }

    // False also when access to the parent is denied.
    private static bool IsParentPresent(string path) =>
        Path.GetDirectoryName(path) is string parent && Directory.Exists(parent);

    // O_NOFOLLOW is the only flag used here whose value differs between the architectures .NET
    // supports. An unknown architecture opens nothing, because a wrong value would be ignored
    // and links would be followed silently.
    private static int? GetNoFollowFlag() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 or Architecture.S390x
            or Architecture.LoongArch64 or Architecture.RiscV64 => 0x20000,
        Architecture.Arm64 or Architecture.Arm or Architecture.Armv6
            or Architecture.Ppc64le => 0x8000,
        _ => null
    };

    private static bool IsFileFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException;

    // Linux flags; O_RDONLY is zero.
    private const int OpenNoControllingTerminal = 0x100;
    internal const int OpenNonBlocking = 0x800;
    internal const int OpenCloseOnExec = 0x80000;

    private const int Enoent = 2;
    internal const int Eintr = 4;
    private const int Enxio = 6;
    private const int Enodev = 19;
    private const int Eloop = 40;

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
    internal static extern int Open(string path, int flags);
}
