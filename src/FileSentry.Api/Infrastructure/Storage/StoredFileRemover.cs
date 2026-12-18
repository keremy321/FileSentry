namespace FileSentry.Api.Infrastructure.Storage;

public static class StoredFileRemover
{
    // Deletes each path and confirms its absence without relying on File.Exists, which also
    // returns false when access is denied. Only a missing file inside an existing parent
    // directory counts as absent: a missing parent (an unmounted, renamed, or replaced storage
    // area) proves nothing about where the bytes are. Any other outcome throws, so callers keep
    // the record charged and its bytes treated as retained.
    public static void DeleteAndConfirmAbsent(params ReadOnlySpan<string> paths)
    {
        // Every parent must be a real directory before anything is unlinked: deleting through
        // a parent replaced by a link would remove a file somewhere else.
        foreach (string path in paths)
        {
            string? parent = Path.GetDirectoryName(path);
            if (parent is null || !IsRealDirectory(parent))
            {
                throw new IOException("A stored file's directory could not be verified.");
            }
        }

        foreach (string path in paths)
        {
            // DirectoryNotFoundException (an IOException) propagates as a failure.
            File.Delete(path);
            ConfirmAbsent(path);
        }
    }

    private static void ConfirmAbsent(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            // The parent must be a real directory, not a link: a storage area replaced by a
            // link would make the deletion land somewhere else.
            string? parent = Path.GetDirectoryName(path);
            if (parent is not null && IsRealDirectory(parent))
            {
                return;
            }

            throw new IOException("Stored file deletion could not be confirmed.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new IOException("Stored file deletion could not be confirmed.");
        }

        throw new IOException("Stored file deletion could not be confirmed.");
    }

    private static bool IsRealDirectory(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            return directory.Exists
                && directory.LinkTarget is null
                && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
