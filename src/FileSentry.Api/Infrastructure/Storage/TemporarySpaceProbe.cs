using System.Runtime.InteropServices;

namespace FileSentry.Api.Infrastructure.Storage;

// AvailableFiles is the number of files and directories that can still be created. It is long.MaxValue if the
// filesystem has no fixed limit, such as Btrfs.
public readonly record struct TemporarySpace(long AvailableBytes, long AvailableFiles);

public interface ITemporarySpaceProbe
{
    // Throws when the space cannot be determined.
    TemporarySpace Read(string directoryPath);
}

// One call for both values, and cheap enough to be repeated many times per second. It needs no permission for
// the directory itself, only for the ones above it.
public sealed class TemporarySpaceProbe : ITemporarySpaceProbe
{
    private const int BufferSize = 256;
    private const int FragmentSizeOffset = 8;
    private const int AvailableBlocksOffset = 32;
    private const int FilesOffset = 40;
    private const int AvailableFilesOffset = 56;

    public TemporarySpace Read(string directoryPath)
    {
        // Other systems are not a deployment target, and .NET does not know the number of files.
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
        {
            return new TemporarySpace(new DriveInfo(directoryPath).AvailableFreeSpace, long.MaxValue);
        }

        byte[] buffer = new byte[BufferSize];
        if (StatVfs(directoryPath, buffer) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            throw new IOException("The free space could not be read.", error);
        }

        return Parse(buffer);
    }

    // The values for a process without special rights, like ClamAV.
    internal static TemporarySpace Parse(byte[] buffer)
    {
        UInt128 bytes = (UInt128)BitConverter.ToUInt64(buffer, FragmentSizeOffset)
            * BitConverter.ToUInt64(buffer, AvailableBlocksOffset);
        ulong files = BitConverter.ToUInt64(buffer, FilesOffset) == 0
            ? long.MaxValue
            : BitConverter.ToUInt64(buffer, AvailableFilesOffset);
        return new TemporarySpace(
            (long)UInt128.Min(bytes, long.MaxValue),
            (long)Math.Min(files, long.MaxValue));
    }

    [DllImport("libc", EntryPoint = "statvfs", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int StatVfs(string path, [Out] byte[] buffer);
}
