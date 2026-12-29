using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Scanning;

// Knows where ClamAV stores its temporary files, and decides whether there is enough space for them.
public sealed class ScanSpaceGuard(
    ITemporarySpaceProbe probe,
    StoragePathProvider storagePaths,
    IOptions<ClamAvOptions> options,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<ScanSpaceGuard> logger)
{
    // Uploads stop at 1 GiB of free space by default, so they never stop the scans. A scan can still use up the
    // difference to the margin.
    public const long MinimumBytesToStart = 512L * 1024 * 1024;
    public const long MinimumFilesToStart = 20_000;

    private volatile bool _waitWasLogged;

    private string DirectoryPath => string.IsNullOrEmpty(options.Value.TemporaryDirectory)
        ? storagePaths.QuarantineRootPath
        : options.Value.TemporaryDirectory;

    // Stops the start of the API if the configured directory cannot be measured.
    public void CheckAtStartup()
    {
        if (string.IsNullOrEmpty(options.Value.TemporaryDirectory))
        {
            logger.LogInformation(
                "ClamAV:TemporaryDirectory is not set. The free space for the temporary files of ClamAV is measured on the disk of the quarantine. This protects a scan only if ClamAV uses the same disk.");
            return;
        }

        bool isUsable = Path.IsPathFullyQualified(DirectoryPath) && Directory.Exists(DirectoryPath);
        try
        {
            isUsable = isUsable && probe.Read(DirectoryPath).AvailableBytes >= 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            isUsable = false;
        }

        if (!isUsable)
        {
            throw new InvalidOperationException(
                "ClamAV:TemporaryDirectory must be the absolute path of the directory in which ClamAV stores its temporary files. The API cannot find it or cannot read its free space.");
        }
    }

    // Call it before a scan. Without enough space no scan should start.
    public bool HasSpaceToStart()
    {
        bool hasSpace;
        try
        {
            TemporarySpace space = probe.Read(DirectoryPath);
            hasSpace = space.AvailableBytes >= MinimumBytesToStart && space.AvailableFiles >= MinimumFilesToStart;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            hasSpace = false;
        }

        if (hasSpace && _waitWasLogged)
        {
            _waitWasLogged = false;
            logger.LogInformation("ClamAV has enough disk space for its temporary files again. Waiting files are scanned now.");
        }

        return hasSpace;
    }

    public void WarnThatFilesWait()
    {
        LogLevel level = warningFilter.GetLevel("scan-space-waiting", LogLevel.Warning, LogLevel.Debug);
        logger.Log(
            level,
            "Files wait in quarantine, because the disk space for the temporary files of ClamAV is too low or cannot be measured. A scan needs at least {MinimumBytes} bytes and {MinimumFiles} files (inodes) that are free.",
            MinimumBytesToStart,
            MinimumFilesToStart);
        _waitWasLogged |= level == LogLevel.Warning;
    }

    public void WarnAboutScan() => logger.Log(
        warningFilter.GetLevel("scan-space-during-scan", LogLevel.Warning, LogLevel.Debug),
        "A scan failed, because the disk space for the temporary files of ClamAV became too low during the scan, or could not be measured often enough. ClamAV may not have scanned the complete file.");

    // Dispose it after the scan.
    public ScanSpaceWatch Watch()
    {
        var watch = new ScanSpaceWatch(() => probe.Read(DirectoryPath), timeProvider);
        watch.Start();
        return watch;
    }
}
