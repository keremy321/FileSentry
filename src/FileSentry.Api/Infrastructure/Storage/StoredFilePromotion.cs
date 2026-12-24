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

    // Directly before the copy gets its final name. If a copy of an earlier attempt has that name,
    // it was compared and is about to be replaced.
    Publishing = 3,

    // The copy has its final name, and still its temporary one if it replaced nothing.
    Published = 4,

    // The copy has only its final name, is verified there, and is on disk.
    RemovingOriginal = 5,

    // The last comparison found that the original is not needed. This is the last moment at which
    // it exists.
    OriginalUnneeded = 6,

    OriginalRemoved = 7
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
// written here, and fails if another process removed the temporary name in the meantime. Only a
// copy of an earlier attempt is replaced, by a rename within clean storage. Clean storage therefore
// needs hard links, which every filesystem meant for Linux servers has. Other platforms are not
// deployment targets and use File.Move.
public static class StoredFilePromotion
{
    private const int CopyBufferSize = 128 * 1024;

    // The smallest unit that can be missing after a power loss. Divides the copy buffer size.
    private const int FilesystemBlockSize = 4096;

    // Returns the errno if an error of the operating system concerns, or may concern, all of storage:
    // no permission (EPERM, EACCES), an I/O error (EIO), a full disk or quota (ENOSPC, EDQUOT), or a
    // read-only filesystem (EROFS). A promotion then waits. Returns null for everything else, also for
    // unknown codes.
    //
    // Some of these can also concern one file, for example a bad sector in the original. Waiting is
    // still right: the clean result and the bytes stay, and other files are promoted meanwhile. A
    // filesystem without hard links never gets better by waiting, although it reports EPERM.
    public static int? GetStorageError(Exception exception)
    {
        if (exception is HardLinksNotSupportedException)
        {
            return null;
        }

        // .NET reports missing permission with the errno in the inner exception.
        Exception? error = exception is UnauthorizedAccessException ? exception.InnerException : exception;
        return error?.HResult is int code and (1 or 5 or 13 or 28 or 30 or 122) ? code : null;
    }

    // Copies the original and gives the copy its final name. Returns the open copy, which the caller
    // closes. A copy of an earlier attempt that already has the name is replaced in one step, because
    // nothing shows whether it is on disk: flushing it again could succeed although an earlier flush
    // failed. Returns null if other content has the name; it is then unchanged and the copy is gone.
    // Throws when the original does not have the expected content or the copy fails. The copy is then
    // removed again if possible, but the temporary name can remain.
    //
    // The caller holds the file lock of the original, so no other promotion uses these names.
    //
    // The clean-up covers the failures a promotion handles. Whatever else ends it, such as the
    // process being killed, leaves the copy for the next attempt.
    public static async Task<FileStream?> TryCopyAsync(
        FileStream original,
        string originalPath,
        string temporaryPath,
        string finalPath,
        long sizeBytes,
        string sha256,
        StorageDisk disk,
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

        var copy = new FileStream(temporaryPath, options);
        bool published = false;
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
            disk.Flush(copy.SafeFileHandle);
            observer?.Invoke(StoredFilePromotionStep.Copied);
            cancellationToken.ThrowIfCancellationRequested();

            if (!OperatingSystem.IsLinux())
            {
                await copy.DisposeAsync();
            }

            if (StoredFileOpener.Check(finalPath, sizeBytes) == StoredFileStatus.Missing)
            {
                observer?.Invoke(StoredFilePromotionStep.Publishing);
                published = OperatingSystem.IsLinux()
                    ? TryLink(copy.SafeFileHandle, finalPath)
                    : TryMove(temporaryPath, finalPath);
            }

            // Also when an entry appeared since the check.
            published = published || await TryReplaceAsync(
                original, originalPath, copy, temporaryPath, finalPath, sha256, observer, cancellationToken);
            if (published)
            {
                observer?.Invoke(StoredFilePromotionStep.Published);
            }

            if (OperatingSystem.IsLinux())
            {
                _ = TryRemove(temporaryPath, copy.SafeFileHandle, sizeBytes);
            }
            else if (!published)
            {
                Remove(temporaryPath);
            }

            return published ? copy : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryRemoveFailedCopy(temporaryPath, copy);
            published = false;
            throw;
        }
        finally
        {
            if (!published)
            {
                await copy.DisposeAsync();
            }
        }
    }

    // Puts the flushed copy in place of what an earlier attempt left under the final name: a complete
    // copy, or an incomplete one from versions before temporary names existed. The final name is
    // never removed, only given to another file in one step.
    //
    // Returns false, and changes nothing, if the final name holds other content. Throws if an entry
    // changed meanwhile. Between the comparisons and the rename, an entry can still be replaced,
    // which requires write access to private storage. The caller therefore identifies and verifies
    // the file again before it removes the original.
    private static async Task<bool> TryReplaceAsync(
        FileStream original,
        string originalPath,
        FileStream copy,
        string temporaryPath,
        string finalPath,
        string sha256,
        StoredFilePromotionObserver? observer,
        CancellationToken cancellationToken)
    {
        _ = StoredFileOpener.TryOpenRead(finalPath, expectedSizeBytes: null, bufferSize: 0, out FileStream? opened);
        await using FileStream? existing = opened;
        if (existing is null)
        {
            return false;
        }

        if (!(existing.Length < original.Length
            ? await IsPartOfAsync(existing, original, allowZeroBlocks: false, cancellationToken)
            : await HasContentAsync(existing, sha256, cancellationToken)))
        {
            return false;
        }

        observer?.Invoke(StoredFilePromotionStep.Publishing);
        if (!OperatingSystem.IsLinux())
        {
            await existing.DisposeAsync();
            File.Move(temporaryPath, finalPath, overwrite: true);
            return true;
        }

        // The final name can also belong to the original, if both areas are one directory.
        EnsureOriginalIsNotNeeded(original.SafeFileHandle, finalPath, existing.SafeFileHandle);
        if (!IsOpenFile(originalPath, original.SafeFileHandle))
        {
            throw new IOException("The quarantined file was replaced during its promotion.");
        }

        if (!IsOpenFile(temporaryPath, copy.SafeFileHandle))
        {
            throw new IOException("The temporary copy of a promotion was replaced.");
        }

        return Rename(temporaryPath, finalPath) == 0
            ? true
            : throw CreateException("The copy could not replace the one of an earlier attempt.");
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

    // Removes what a promotion left under its temporary name. The caller has verified the complete
    // file. After a power loss, blocks that were not flushed yet can read as zeros, so those count
    // as part of a copy too. Returns false, and changes nothing, for any other content.
    //
    // If the copy also has the final name, only the temporary one is removed.
    public static async Task<bool> TryRemoveTemporaryCopyAsync(
        string path,
        string finalPath,
        FileStream complete,
        CancellationToken cancellationToken)
    {
        // Of any size: the copy can be incomplete.
        StoredFileStatus status = StoredFileOpener.TryOpenRead(
            path,
            expectedSizeBytes: null,
            bufferSize: 0,
            out FileStream? opened);
        if (opened is null)
        {
            if (status == StoredFileStatus.Unsafe && AreSameFile(path, finalPath))
            {
                Remove(path);
                return true;
            }

            return status == StoredFileStatus.Missing
                || StorageInspector.Probe(path).Status == StorageProbeStatus.Absent;
        }

        await using FileStream copy = opened;
        if (!await IsPartOfAsync(copy, complete, allowZeroBlocks: true, cancellationToken))
        {
            return false;
        }

        if (OperatingSystem.IsLinux() && !IsOpenFileOrGone(path, copy.SafeFileHandle))
        {
            return false;
        }

        Remove(path);
        return true;
    }

    // Whether everything in the copy is at the same place in the complete file.
    public static async Task<bool> IsPartOfAsync(
        FileStream copy,
        FileStream complete,
        bool allowZeroBlocks,
        CancellationToken cancellationToken)
    {
        long length = copy.Length;
        if (length > complete.Length)
        {
            return false;
        }

        byte[] expected = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        byte[] actual = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            copy.Position = 0;
            complete.Position = 0;
            for (long remaining = length; remaining > 0;)
            {
                int count = (int)Math.Min(remaining, CopyBufferSize);
                await copy.ReadExactlyAsync(actual.AsMemory(0, count), cancellationToken);
                await complete.ReadExactlyAsync(expected.AsMemory(0, count), cancellationToken);
                if (!IsPart(actual.AsSpan(0, count), expected.AsSpan(0, count), allowZeroBlocks))
                {
                    return false;
                }

                remaining -= count;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(expected, clearArray: true);
            ArrayPool<byte>.Shared.Return(actual, clearArray: true);
        }
    }

    private static bool IsPart(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected, bool allowZeroBlocks)
    {
        if (actual.SequenceEqual(expected))
        {
            return true;
        }

        for (int offset = 0; allowZeroBlocks && offset < actual.Length; offset += FilesystemBlockSize)
        {
            int count = Math.Min(FilesystemBlockSize, actual.Length - offset);
            ReadOnlySpan<byte> block = actual.Slice(offset, count);
            if (!block.SequenceEqual(expected.Slice(offset, count)) && block.ContainsAnyExcept((byte)0))
            {
                return false;
            }
        }

        return allowZeroBlocks;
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

    // Removes an entry of a promotion, or the temp file of an upload, and confirms that it is gone.
    // Unlike StoredFileRemover it accepts a storage area that is a link, as opening and copying do:
    // the entry was identified before, or has a name that only promotions use, and the charge of a
    // record never depends on the removal.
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

    // As above, but a confirmed absence also counts. Throws if the entry cannot be compared.
    internal static bool IsOpenFileOrGone(string path, SafeFileHandle handle)
    {
        try
        {
            return IsOpenFile(path, handle);
        }
        catch (IOException) when (StorageInspector.Probe(path).Status == StorageProbeStatus.Absent)
        {
            return true;
        }
    }

    // True when two open files are the same one. Linux only; other platforms return false.
    public static bool AreSameFile(SafeFileHandle handle, SafeFileHandle other) =>
        OperatingSystem.IsLinux()
        && StorageInspector.DescribeHandle(handle) is StorageEntryFacts facts
        && StorageInspector.DescribeHandle(other) is StorageEntryFacts otherFacts
        && facts.IsSameFile(otherFacts);

    // The last check before the original is removed. The verified file must be another file than the
    // original, and clean storage must still hold it under its name. Both areas can lead to one
    // directory, for example through a volume that is mounted twice, and an area can be replaced
    // while a promotion runs. Compares the open files, because names can change. Linux only.
    public static void EnsureOriginalIsNotNeeded(
        SafeFileHandle original,
        string cleanPath,
        SafeFileHandle verified)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        if (StorageInspector.DescribeHandle(original) is not StorageEntryFacts originalFacts
            || StorageInspector.DescribeHandle(verified) is not StorageEntryFacts verifiedFacts)
        {
            throw new IOException("The stored files could not be compared.");
        }

        if (verifiedFacts.IsSameFile(originalFacts))
        {
            throw new IOException("Quarantine and clean storage hold the same file.");
        }

        if (!IsOpenFile(cleanPath, verified))
        {
            throw new IOException("The file in clean storage was replaced during its promotion.");
        }
    }

    // Makes created and removed names in a storage area survive a power loss. Linux only.
    public static void FlushDirectory(string path, StorageDisk disk)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int descriptor;
        do
        {
            descriptor = StoredFileOpener.Open(
                path,
                StoredFileOpener.OpenNonBlocking | StoredFileOpener.OpenCloseOnExec);
        }
        while (descriptor < 0 && Marshal.GetLastPInvokeError() == StoredFileOpener.Eintr);

        if (descriptor < 0)
        {
            throw CreateException("A storage area could not be opened.");
        }

        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        disk.Flush(handle);
    }

    // Also used for uploads that enter quarantine.
    internal static async Task CopyContentAsync(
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
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static bool Matches(byte[] hash, string sha256) => string.Equals(
        Convert.ToHexString(hash),
        sha256,
        StringComparison.OrdinalIgnoreCase);

    // Best effort. A file that replaced the temporary one stays.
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

    private static bool TryMove(string temporaryPath, string finalPath)
    {
        try
        {
            File.Move(temporaryPath, finalPath, overwrite: false);
        }
        catch (IOException exception) when (StorageErrors.IsDestinationExists(exception))
        {
            return false;
        }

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

    [DllImport("libc", EntryPoint = "rename", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Rename(string oldPath, string newPath);
}
