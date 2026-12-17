namespace FileSentry.Api.Infrastructure.Storage;

public static class StoredFileRemover
{
    // Deletes each path and confirms its absence without relying on File.Exists, which also
    // returns false when access is denied. Any outcome other than a confirmed missing file
    // throws, so callers keep the record charged and its bytes treated as retained.
    public static void DeleteAndConfirmAbsent(params ReadOnlySpan<string> paths)
    {
        foreach (string path in paths)
        {
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                // A missing parent directory means the file cannot exist.
            }

            ConfirmAbsent(path);
        }
    }

    private static void ConfirmAbsent(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        throw new IOException("Stored file deletion could not be confirmed.");
    }
}
