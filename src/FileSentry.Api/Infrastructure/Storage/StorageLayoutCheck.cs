namespace FileSentry.Api.Infrastructure.Storage;

// Checks at startup that promotions can work with the configured storage areas. It writes one
// empty file to clean storage, gives it a second name, and removes both names again. If the process
// is killed in between, storage maintenance reports what is left.
public static class StorageLayoutCheck
{
    public static void Run(StoragePathProvider storagePaths, ILogger logger) =>
        Run(storagePaths, storagePaths.CreateStorageName(Guid.NewGuid()), logger);

    internal static void Run(StoragePathProvider storagePaths, string storageName, ILogger logger)
    {
        string temporaryPath = storagePaths.GetPromotionPath(storageName);
        string finalPath = storagePaths.GetCleanPath(storageName);
        string sameEntryInQuarantine = Path.Combine(
            storagePaths.QuarantineRootPath,
            Path.GetFileName(temporaryPath));
        bool shared = false;
        try
        {
            // Fails if the name exists, so everything removed below was created here.
            using var file = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Delete);
            bool linked = false;
            try
            {
                shared = StorageInspector.Probe(sameEntryInQuarantine).Status == StorageProbeStatus.Present;
                linked = !shared
                    && OperatingSystem.IsLinux()
                    && StoredFilePromotion.TryLink(file.SafeFileHandle, finalPath);
            }
            finally
            {
                TryRemove(temporaryPath, logger);
                if (linked)
                {
                    TryRemove(finalPath, logger);
                }
            }
        }
        catch (HardLinksNotSupportedException exception)
        {
            // Downloads still work, so the API starts.
            logger.LogError(
                "Clean storage does not allow hard links (error {ErrorCode}). Clean files cannot be stored there; they will end as ScanFailed or keep waiting. Use a filesystem such as ext4, XFS, Btrfs, or ZFS, and check that nothing restricts links. Health checks do not report this.",
                exception.HResult);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Filesystem exceptions carry storage paths, so only their type is logged.
            logger.LogError(
                "Clean storage could not be checked at startup ({ExceptionType}, error {ErrorCode}). Clean files may not be stored until it is writable.",
                exception.GetType().Name,
                exception.HResult);
        }

        if (shared)
        {
            throw new InvalidOperationException(
                "Quarantine and clean storage are the same directory. Give each its own directory or volume.");
        }
    }

    private static void TryRemove(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                "An empty file of the startup check could not be removed from clean storage ({ExceptionType}). Storage maintenance will report it.",
                exception.GetType().Name);
        }
    }
}
