using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

// The two filesystem calls that decide whether an accepted upload survives a power loss. Tests
// register a subclass to record them, to let them fail, or to act like a filesystem without
// unnamed files.
public class UploadDisk
{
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
        while (error == Eintr);

        if (descriptor >= 0)
        {
            return new SafeFileHandle(descriptor, ownsHandle: true);
        }

        // Without the path, because the message can reach a log.
        return error is Eisdir or Eopnotsupp
            ? null
            : throw new IOException("A file could not be created in quarantine.", error);
    }

    // Returns only when the operating system reports the data as written to disk. Never call it
    // again for the same file after a failure: Linux reports a write error once and may drop the
    // data, so the second call can succeed although the data is lost.
    public virtual void Flush(SafeFileHandle handle) => RandomAccess.FlushToDisk(handle);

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

    // 0666, which the process umask reduces, as for the temp file.
    private const int NewFileMode = 0x1B6;

    private const int Eintr = 4;
    private const int Eisdir = 21;
    private const int Eopnotsupp = 95;

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Open(string path, int flags, int mode);
}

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
    UploadDisk disk) : IDisposable
{
    private readonly string _directory = Path.GetDirectoryName(quarantinePath)
        ?? throw new ArgumentException("A quarantine path needs a directory.", nameof(quarantinePath));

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
            await using var named = new FileStream(
                quarantinePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 0);
            CreatedEntry = true;
            await WriteAsync(named, cancellationToken);
        }
        else if (StoredFilePromotion.TryLink(_copy.SafeFileHandle, quarantinePath))
        {
            CreatedEntry = true;
        }
        else
        {
            throw new IOException("The generated quarantine path is unexpectedly occupied.");
        }

        StoredFilePromotion.FlushDirectory(_directory, disk.Flush);
    }

    // Frees the space of a copy that got no name. Call it before the reservation is released.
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
