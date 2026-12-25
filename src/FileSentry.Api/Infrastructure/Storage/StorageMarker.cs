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
        StoredFileStatus status = StoredFileOpener.TryOpenRead(
            Path.Combine(areaPath, FileName),
            expectedSizeBytes: null,
            bufferSize: 0,
            out FileStream? content);
        using (content)
        {
            if (status != StoredFileStatus.Available || content is null)
            {
                return status == StoredFileStatus.Missing
                    ? StorageMarkerStatus.Missing
                    : StorageMarkerStatus.Unreadable;
            }

            try
            {
                // One byte more than allowed, so that a longer file is noticed.
                byte[] buffer = new byte[MaximumLength + 1];
                int length = content.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                return Parse(buffer.AsSpan(0, length)) switch
                {
                    null => StorageMarkerStatus.Unreadable,
                    (StorageArea markedArea, Guid markedId)
                        when markedArea == area && markedId == installationId => StorageMarkerStatus.Matches,
                    _ => StorageMarkerStatus.Foreign
                };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return StorageMarkerStatus.Unreadable;
            }
        }
    }

    // Creates the marker so that it is complete and on disk, or not there at all. Call it only for a
    // missing marker, while holding StorageLockKeys.StorageIdentityKey. Read the marker again
    // afterwards: another installation can have created its own in between.
    public static void Create(string areaPath, StorageArea area, Guid installationId, StorageDisk disk)
    {
        byte[] content = Format(area, installationId);
        string path = Path.Combine(areaPath, FileName);
        if (!TryCreateLinked(areaPath, path, content, disk))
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

            // One rename. Without overwriting, .NET links and unlinks, and a crash in between would leave
            // a marker with two names, which is never opened.
            File.Move(temporaryPath, path, overwrite: true);
        }

        StoredFilePromotion.FlushDirectory(areaPath, disk);
    }

    internal static byte[] Format(StorageArea area, Guid installationId) =>
        Encoding.ASCII.GetBytes($"filesentry-storage 1 {GetName(area)} {installationId:N}\n");

    // Accepts only exactly what Format produces.
    private static (StorageArea Area, Guid InstallationId)? Parse(ReadOnlySpan<byte> content)
    {
        string text = Encoding.ASCII.GetString(content);
        string[] parts = text.TrimEnd('\n').Split(' ');
        if (parts.Length != 4 || !Guid.TryParseExact(parts[3], "N", out Guid installationId))
        {
            return null;
        }

        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            if (content.SequenceEqual(Format(area, installationId)))
            {
                return (area, installationId);
            }
        }

        return null;
    }

    // A file without a name gets its name in one step that never replaces anything. False means that
    // the filesystem does not support this.
    private static bool TryCreateLinked(string areaPath, string path, byte[] content, StorageDisk disk)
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
                return StoredFilePromotion.TryLink(handle, path)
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
