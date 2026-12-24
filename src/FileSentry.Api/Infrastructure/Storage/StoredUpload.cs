using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

// Puts one accepted upload into quarantine so that its bytes and its name are on disk before the
// database record is committed.
//
// The bytes are always copied from the open temp file, also where a rename would work, so one
// way covers one filesystem and two. The copy has no name until it is complete and flushed, so
// the slow part needs no database lock. Giving it its name is one step that never replaces an
// entry. A crash leaves either no entry or a complete file with one name. Linking the temp file
// itself could leave it with two names, which nothing may open or remove.
//
// Filesystems without unnamed files, and platforms other than Linux, write the copy under its
// final name instead. That is only allowed under the per-file lock, so the flush happens there.
public sealed class StoredUpload(
    string quarantinePath,
    FileStream tempFile,
    long sizeBytes,
    string sha256,
    StorageDisk disk) : IDisposable
{
    private readonly string _directory = Path.GetDirectoryName(quarantinePath)
        ?? throw new ArgumentException("A quarantine path needs a directory.", nameof(quarantinePath));

    // Stays open until the cleanup is done, because it tells which file this upload created.
    private FileStream? _copy;

    // True from the moment this upload created the entry in quarantine. Only then may its cleanup
    // remove that entry. A failed attempt to create it leaves nothing behind.
    public bool CreatedEntry { get; private set; }

    // Call it before taking database locks.
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (disk.TryCreateUnnamedFile(_directory) is not SafeFileHandle handle)
        {
            return;
        }

        try
        {
            _copy = new FileStream(handle, FileAccess.Write, bufferSize: 0, handle.IsAsync);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        await WriteAsync(_copy, cancellationToken);
    }

    // Call it while holding the per-file lock, and commit the record only after it returned. If it
    // throws, the caller removes the entry when CreatedEntry is set.
    public async Task PublishAsync(CancellationToken cancellationToken)
    {
        if (_copy is null)
        {
            // Fails if anything has the name, including a link.
            _copy = new FileStream(
                quarantinePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete,
                bufferSize: 0);
            CreatedEntry = true;
            await WriteAsync(_copy, cancellationToken);
        }
        else if (StoredFilePromotion.TryLink(_copy.SafeFileHandle, quarantinePath))
        {
            CreatedEntry = true;
        }
        else
        {
            throw new IOException("The generated quarantine path is unexpectedly occupied.");
        }

        StoredFilePromotion.FlushDirectory(_directory, disk);
    }

    // Removes the entry of an upload that was not committed, and confirms that it is gone. Returns
    // false, and changes nothing, if the name now belongs to another file. Throws if the removal
    // cannot be confirmed. Call it only when CreatedEntry is set.
    public bool TryRemoveEntry()
    {
        if (OperatingSystem.IsLinux()
            && !StoredFilePromotion.IsOpenFileOrGone(quarantinePath, _copy!.SafeFileHandle))
        {
            return false;
        }

        StoredFileRemover.DeleteAndConfirmAbsent(quarantinePath);
        return true;
    }

    // Frees the space of a copy that has no name. Call it after the cleanup of the entry and before
    // the reservation is released.
    public void Dispose() => _copy?.Dispose();

    // Fails if the bytes are not those that were received and validated.
    private async Task WriteAsync(FileStream target, CancellationToken cancellationToken)
    {
        await StoredFilePromotion.CopyContentAsync(
            tempFile,
            target,
            sizeBytes,
            sha256,
            observer: null,
            cancellationToken);
        disk.Flush(target.SafeFileHandle);
    }
}
