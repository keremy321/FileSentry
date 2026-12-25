using System.Text;
using FileSentry.Api.Application.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

public enum StorageMarkerStatus
{
    // The marker of this installation for this area.
    Matches = 0,

    // A valid marker of another installation or of another area.
    Foreign = 1,

    // Confirmed: the area exists and has no marker.
    Missing = 2,

    // Not readable, not a regular file, or not valid content. It proves nothing.
    Unreadable = 3
}

// The small file in each storage area that says which installation and which area it belongs to. It
// protects against mistakes with volumes, not against someone who can write to storage.
public static class StorageMarker
{
    public const string FileName = ".filesentry-storage";

    // Only used on filesystems without unnamed files or hard links. A crash can leave it behind.
    internal const string TemporaryFileName = FileName + ".new";

    private const int MaximumLength = 128;

    public static bool IsMarkerName(ReadOnlySpan<char> name) =>
        name.SequenceEqual(FileName) || name.SequenceEqual(TemporaryFileName);

    // Without an ID in the database, every valid marker is foreign.
    public static StorageMarkerStatus Read(string areaPath, StorageArea area, Guid? installationId)
    {
        (StoredFileStatus status, byte[]? content) = ReadContent(areaPath);
        if (content is null)
        {
            return status == StoredFileStatus.Missing ? StorageMarkerStatus.Missing : StorageMarkerStatus.Unreadable;
        }

        if (installationId is Guid expectedId && content.AsSpan().SequenceEqual(Format(area, expectedId)))
        {
            return StorageMarkerStatus.Matches;
        }

        return IsValid(content) ? StorageMarkerStatus.Foreign : StorageMarkerStatus.Unreadable;
    }

    // Null if there is no content of an allowed length.
    internal static (StoredFileStatus Status, byte[]? Content) ReadContent(string areaPath)
    {
        StoredFileStatus status = StoredFileOpener.TryOpenRead(
            Path.Combine(areaPath, FileName),
            expectedSizeBytes: null,
            bufferSize: 0,
            out FileStream? file);
        using (file)
        {
            if (file is null)
            {
                return (status, null);
            }

            try
            {
                // One byte more than allowed, so that a longer file is noticed.
                Span<byte> buffer = stackalloc byte[MaximumLength + 1];
                int length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                return length > MaximumLength
                    ? (StoredFileStatus.UnexpectedSize, null)
                    : (status, buffer[..length].ToArray());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (StoredFileStatus.Unreadable, null);
            }
        }
    }

    // Creates the marker so that it is complete and on disk, or not there at all. It never replaces one.
    // Call it only while holding StorageLockKeys.StorageIdentityKey, and read the marker again afterwards.
    public static void Create(string areaPath, StorageArea area, Guid installationId, StorageDisk disk)
    {
        byte[] content = Format(area, installationId);
        if (!TryCreateLinked(areaPath, content, disk))
        {
            RenameInto(areaPath, content, disk);
        }

        StoredFilePromotion.FlushDirectory(areaPath, disk);
    }

    // For the command of the operator: also replaces a marker of another installation, a damaged one, or a
    // link, without following it.
    public static void Replace(string areaPath, StorageArea area, Guid installationId, StorageDisk disk)
    {
        RenameInto(areaPath, Format(area, installationId), disk);
        StoredFilePromotion.FlushDirectory(areaPath, disk);
    }

    internal static byte[] Format(StorageArea area, Guid installationId) =>
        Encoding.ASCII.GetBytes($"filesentry-storage 1 {GetName(area)} {installationId:N}\n");

    // Accepts only exactly what Format produces.
    private static bool IsValid(byte[] content)
    {
        string[] parts = Encoding.ASCII.GetString(content).TrimEnd('\n').Split(' ');
        return parts.Length == 4
            && Guid.TryParseExact(parts[3], "N", out Guid installationId)
            && StorageIdentityPolicy.Areas.Any(area => content.AsSpan().SequenceEqual(Format(area, installationId)));
    }

    // One rename, so a crash leaves the old marker or the new one, and at most a temporary file.
    private static void RenameInto(string areaPath, byte[] content, StorageDisk disk)
    {
        string temporaryPath = Path.Combine(areaPath, TemporaryFileName);
        // Left by a crash. Creating fails if anything has the name, so no link is followed.
        File.Delete(temporaryPath);
        using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
        {
            file.Write(content);
            file.Flush();
            disk.Flush(file.SafeFileHandle);
        }

        // Without overwriting, .NET links and unlinks, and a crash in between would leave a marker with
        // two names, which is never opened.
        File.Move(temporaryPath, Path.Combine(areaPath, FileName), overwrite: true);
    }

    // A file without a name gets its name in one step that never replaces anything. False means that
    // the filesystem does not support this.
    private static bool TryCreateLinked(string areaPath, byte[] content, StorageDisk disk)
    {
        if (disk.TryCreateUnnamedFile(areaPath) is not SafeFileHandle handle)
        {
            return false;
        }

        using (handle)
        {
            RandomAccess.Write(handle, content, fileOffset: 0);
            disk.Flush(handle);
            try
            {
                return StoredFilePromotion.TryLink(handle, Path.Combine(areaPath, FileName))
                    ? true
                    : throw new IOException("A storage marker appeared while it was being created.");
            }
            catch (HardLinksNotSupportedException)
            {
                return false;
            }
        }
    }

    private static string GetName(StorageArea area) => area switch
    {
        StorageArea.Temp => "temp",
        StorageArea.Quarantine => "quarantine",
        StorageArea.Clean => "clean",
        _ => throw new ArgumentOutOfRangeException(nameof(area))
    };
}
