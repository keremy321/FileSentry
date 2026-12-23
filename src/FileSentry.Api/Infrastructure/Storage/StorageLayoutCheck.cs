namespace FileSentry.Api.Infrastructure.Storage;

// Checks at startup that promotions can work with the configured storage areas. It writes one
// empty file to clean storage and removes it again. If it is ever left behind, its names are those
// of a promotion without a record, which storage maintenance reports and removes.
public static class StorageLayoutCheck
{
    public static void Run(StoragePathProvider storagePaths, ILogger logger)
    {
        string storageName = storagePaths.CreateStorageName(Guid.NewGuid());
        string temporaryPath = storagePaths.GetPromotionPath(storageName);
        string finalPath = storagePaths.GetCleanPath(storageName);
        string sameEntryInQuarantine = Path.Combine(
            storagePaths.QuarantineRootPath,
            Path.GetFileName(temporaryPath));
        bool shared;
        try
        {
            using var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                shared = StorageInspector.Probe(sameEntryInQuarantine).Status == StorageProbeStatus.Present;
                if (!shared && OperatingSystem.IsLinux())
                {
                    _ = StoredFilePromotion.TryLink(file.SafeFileHandle, finalPath);
                }
            }
            finally
            {
                File.Delete(temporaryPath);
                File.Delete(finalPath);
            }
        }
        catch (HardLinksNotSupportedException)
        {
            // Downloads still work, so the API starts.
            logger.LogError(
                "Clean storage does not support hard links. Clean files cannot be stored there and will end as ScanFailed. Use a filesystem such as ext4, XFS, Btrfs, or ZFS. Health checks do not report this.");
            return;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Clean storage could not be checked at startup ({ExceptionType}). Clean files may not be stored until it is writable.",
                exception.GetType().Name);
            return;
        }

        if (shared)
        {
            throw new InvalidOperationException(
                "Quarantine and clean storage are the same directory. Give each its own directory or volume.");
        }
    }
}
