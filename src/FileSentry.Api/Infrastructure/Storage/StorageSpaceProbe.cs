namespace FileSentry.Api.Infrastructure.Storage;

// FilesystemId is equal for two directories that draw on the same free space. It says nothing
// about whether a file can be renamed between them: two mounts of one filesystem (such as
// Compose's named volumes) share free space, yet a rename between them fails and becomes a copy.
public readonly record struct StorageSpace(string FilesystemId, long AvailableBytes);

public interface IStorageSpaceProbe
{
    // Throws when the filesystem or its free space cannot be determined.
    StorageSpace Read(string directoryPath);
}

public sealed class StorageSpaceProbe : IStorageSpaceProbe
{
    public StorageSpace Read(string directoryPath)
    {
        var drive = new DriveInfo(directoryPath);

        // The space available to this unprivileged process, not the total free space.
        long availableBytes = drive.AvailableFreeSpace;
        return new StorageSpace(GetFilesystemId(directoryPath, drive), availableBytes);
    }

    private static string GetFilesystemId(string directoryPath, DriveInfo drive)
    {
        if (!OperatingSystem.IsLinux())
        {
            // Not a deployment target: treating every area as one filesystem is always safe,
            // because it can only make reservations add up that need not.
            return "shared";
        }

        // Subvolumes and datasets of these filesystems have their own device number but draw on
        // one common pool, so device numbers alone would miss that they share free space.
        string format = drive.DriveFormat;
        return format is "btrfs" or "zfs" or "bcachefs"
            ? $"pool:{format}"
            : $"device:{StorageInspector.GetDeviceId(directoryPath)}";
    }
}
