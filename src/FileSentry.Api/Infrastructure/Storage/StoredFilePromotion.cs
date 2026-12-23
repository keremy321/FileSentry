using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

// The points at which a promotion can be interrupted. After each of them the next attempt
// finishes the promotion from what is in storage.
public enum StoredFilePromotionStep
{
    // The original is open and checked. Nothing was written yet.
    Starting = 0,

    // Reached once per written block. The copy is incomplete and has only its temporary name.
    Copying = 1,

    // The copy is complete, verified, and on disk, still only under its temporary name.
    Copied = 2,

    // The copy has its final name as well as its temporary one.
    Published = 3,

    // The copy has only its final name, is verified there, and is on disk. This is the last
    // moment at which the original exists.
    RemovingOriginal = 4,

    OriginalRemoved = 5
}

// Tests register an observer to interrupt a promotion or to change storage at a known point.
public delegate void StoredFilePromotionObserver(StoredFilePromotionStep step);

// Its name reaches the log, where the types of filesystem exceptions are reported.
public sealed class HardLinksNotSupportedException(int error)
    : IOException("The filesystem does not support hard links.", error);

// Filesystem steps of a promotion. The copy is written under a temporary name, checked, and
// flushed before it gets its final name in one step, so the final name never refers to an
// incomplete file, whether or not both areas are on one volume. A rename is not used even where
// it would work: it moves whatever has the original's name at that moment, while the copy reads
// the file that was opened and checked.
//
// On Linux the final name is linked to the open file. That never replaces an existing entry, which
// File.Move does when the entry appears after its own check. It also publishes exactly the bytes
// written here, and fails if another process removed the temporary name in the meantime. Clean
// storage therefore needs hard links, which every filesystem meant for Linux servers has. Other
// platforms are not deployment targets and use File.Move.
public static class StoredFilePromotion
{
    private const int CopyBufferSize = 128 * 1024;

    // Copies the original and gives the copy its final name. Returns false if something already
    // has that name; it is then unchanged and the copy is gone. Throws when the original does not
    // have the expected content or the copy fails. The copy is then removed again if possible,
    // but the temporary name can remain.
    //
    // The clean-up covers the failures a promotion handles. Whatever else ends it, such as the
    // process being killed, leaves the copy for the next attempt.
    public static async Task<bool> TryCopyAsync(
        FileStream original,
        string temporaryPath,
        string finalPath,
        long sizeBytes,
        string sha256,
        StoredFilePromotionObserver? observer,
        CancellationToken cancellationToken)
    {
        observer?.Invoke(StoredFilePromotionStep.Starting);

        // An existing entry, including a link or a FIFO, makes this fail. The handle also holds the
        // file lock that storage maintenance respects.
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 0
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var copy = new FileStream(temporaryPath, options);
        try
        {
            await CopyContentAsync(original, copy, sizeBytes, sha256, observer, cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                // The same permissions a move keeps.
                File.SetUnixFileMode(
                    copy.SafeFileHandle,
                    File.GetUnixFileMode(original.SafeFileHandle) & AllPermissions);
            }

            // On disk before the final name exists, or a power loss could leave an incomplete
            // file under it.
            copy.Flush(flushToDisk: true);
            observer?.Invoke(StoredFilePromotionStep.Copied);
            cancellationToken.ThrowIfCancellationRequested();

            if (!OperatingSystem.IsLinux())
            {
                await copy.DisposeAsync();
                return TryMove(temporaryPath, finalPath, observer);
            }

            bool published = TryLink(copy.SafeFileHandle, finalPath);
            if (published)
            {
                observer?.Invoke(StoredFilePromotionStep.Published);
            }

            _ = TryRemove(temporaryPath, copy.SafeFileHandle, sizeBytes);
            return published;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryRemoveFailedCopy(temporaryPath, copy);
            throw;
        }
    }

    // Reads the open file from its beginning.
    public static async Task<bool> HasContentAsync(
        FileStream content,
        string sha256,
        CancellationToken cancellationToken)
    {
        content.Position = 0;
        return Matches(await SHA256.HashDataAsync(content, cancellationToken), sha256);
    }

    // Removes an incomplete copy that has the final name. Versions before temporary names existed
    // could leave one. Only a file that is shorter than the original and equal to its beginning
    // qualifies, so nothing is lost that the original does not contain. Returns false, and changes
    // nothing, for everything else. The caller has verified the original.
    public static async Task<bool> TryRemoveIncompleteCopyAsync(
        string path,
        FileStream original,
        CancellationToken cancellationToken)
    {
        StorageProbe probe = StorageInspector.Probe(path);
        if (probe.Status != StorageProbeStatus.Present
            || probe.Length >= original.Length
            || StoredFileOpener.TryOpenRead(path, probe.Length, bufferSize: 0, out FileStream? opened)
                != StoredFileStatus.Available)
        {
            return false;
        }

        await using FileStream incomplete = opened!;
        byte[] expected = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        byte[] actual = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            original.Position = 0;
            for (long remaining = probe.Length; remaining > 0;)
            {
                int count = (int)Math.Min(remaining, CopyBufferSize);
                await incomplete.ReadExactlyAsync(actual.AsMemory(0, count), cancellationToken);
                await original.ReadExactlyAsync(expected.AsMemory(0, count), cancellationToken);
                if (!actual.AsSpan(0, count).SequenceEqual(expected.AsSpan(0, count)))
                {
                    return false;
                }

                remaining -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(expected);
            ArrayPool<byte>.Shared.Return(actual);
        }

        return TryRemove(path, incomplete.SafeFileHandle, probe.Length);
    }

    // Removes the name of an open file. Returns false, and changes nothing, if the name now belongs
    // to another file or the file no longer has this size. Throws if the removal cannot be
    // confirmed. A missing entry counts as removed. Between the comparison and the removal the
    // entry can still be replaced, which requires write access to private storage.
    public static bool TryRemove(string path, SafeFileHandle handle, long sizeBytes)
    {
        if (OperatingSystem.IsLinux()
            && StorageInspector.Probe(path).Status != StorageProbeStatus.Absent)
        {
            if (StorageInspector.DescribeHandle(handle) is not StorageEntryFacts opened
                || StorageInspector.DescribeEntry(path) is not StorageEntryFacts entry)
            {
                throw new IOException("A stored file could not be compared with its open handle.");
            }

            if (!entry.IsSameFile(opened) || entry.Length != sizeBytes)
            {
                return false;
            }
        }

        Remove(path);
        return true;
    }

    // Removes an entry of a promotion and confirms that it is gone. Unlike StoredFileRemover it
    // accepts a storage area that is a link, as opening and copying do: the entry was identified
    // before, or has a name that only promotions use, and no charge depends on the removal.
    public static void Remove(string path)
    {
        File.Delete(path);
        if (StorageInspector.Probe(path).Status != StorageProbeStatus.Absent)
        {
            throw new IOException("The removal of a stored file could not be confirmed.");
        }
    }

    // True when both names belong to one regular file, as after a promotion that stopped between
    // giving the copy its final name and removing the temporary one.
    public static bool AreSameFile(string path, string otherPath) =>
        OperatingSystem.IsLinux()
        && StorageInspector.DescribeEntry(path) is { IsRegularFile: true } entry
        && StorageInspector.DescribeEntry(otherPath) is StorageEntryFacts other
        && entry.IsSameFile(other);

    // True when a name belongs to the open file. Linux only; other platforms return false.
    public static bool IsOpenFile(string path, SafeFileHandle handle)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        if (StorageInspector.DescribeHandle(handle) is not StorageEntryFacts opened
            || StorageInspector.DescribeEntry(path) is not StorageEntryFacts entry)
        {
            throw new IOException("A stored file could not be compared with its open handle.");
        }

        return entry.IsSameFile(opened);
    }

    // Makes created and removed names in a storage area survive a power loss. Linux only.
    public static void FlushDirectory(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int descriptor = StoredFileOpener.Open(
            path,
            StoredFileOpener.OpenNonBlocking | StoredFileOpener.OpenCloseOnExec);
        if (descriptor < 0)
        {
            throw CreateException("A storage area could not be opened.");
        }

        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        // Ignores only that a filesystem does not support this for directories.
        RandomAccess.FlushToDisk(handle);
    }

    private static async Task CopyContentAsync(
        FileStream original,
        FileStream copy,
        long sizeBytes,
        string sha256,
        StoredFilePromotionObserver? observer,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            original.Position = 0;
            long copiedBytes = 0;
            int count;
            while ((count = await original.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)) > 0)
            {
                copiedBytes += count;
                if (copiedBytes > sizeBytes)
                {
                    // Never write more than the space reserved for the copy.
                    break;
                }

                await copy.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                hash.AppendData(buffer, 0, count);
                observer?.Invoke(StoredFilePromotionStep.Copying);
            }

            if (copiedBytes != sizeBytes || !Matches(hash.GetHashAndReset(), sha256))
            {
                throw new IOException("The file to promote is not the file that was uploaded.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool Matches(byte[] hash, string sha256) => string.Equals(
        Convert.ToHexString(hash),
        sha256,
        StringComparison.OrdinalIgnoreCase);

    // Best effort. Another worker may have replaced the temporary file with its own, which must
    // stay.
    private static void TryRemoveFailedCopy(string temporaryPath, FileStream copy)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                _ = TryRemove(temporaryPath, copy.SafeFileHandle, copy.Length);
            }
            else
            {
                copy.Dispose();
                Remove(temporaryPath);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // The caller reports the first failure and counts what is left.
        }
    }

    // Gives an open file another name. Returns false if something already has that name.
    internal static bool TryLink(SafeFileHandle handle, string finalPath)
    {
        bool referenced = false;
        try
        {
            handle.DangerousAddRef(ref referenced);
            string openFile = $"/proc/self/fd/{handle.DangerousGetHandle()}";
            if (LinkAt(AtFdCwd, openFile, AtFdCwd, finalPath, AtSymlinkFollow) == 0)
            {
                return true;
            }

            int error = Marshal.GetLastPInvokeError();
            if (StorageErrors.IsHardLinkUnsupported(error))
            {
                throw new HardLinksNotSupportedException(error);
            }

            var exception = new IOException("The copy could not be given its final name.", error);
            return StorageErrors.IsDestinationExists(exception) ? false : throw exception;
        }
        finally
        {
            if (referenced)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static bool TryMove(
        string temporaryPath,
        string finalPath,
        StoredFilePromotionObserver? observer)
    {
        try
        {
            File.Move(temporaryPath, finalPath, overwrite: false);
        }
        catch (IOException exception) when (StorageErrors.IsDestinationExists(exception))
        {
            Remove(temporaryPath);
            return false;
        }

        observer?.Invoke(StoredFilePromotionStep.Published);
        return true;
    }

    // Without the path, because the message can reach a log.
    private static IOException CreateException(string message) =>
        new(message, Marshal.GetLastPInvokeError());

    private const UnixFileMode AllPermissions =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const int AtFdCwd = -100;
    private const int AtSymlinkFollow = 0x400;

    [DllImport("libc", EntryPoint = "linkat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int LinkAt(
        int oldDirectory,
        string oldPath,
        int newDirectory,
        string newPath,
        int flags);
}
