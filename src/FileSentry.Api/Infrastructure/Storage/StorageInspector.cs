using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.Api.Infrastructure.Storage;

public enum StorageEntryKind
{
    RegularFile = 0,
    Directory = 1,
    SymbolicLink = 2,

    // The entry's attributes could not be read; it is never acted on.
    Unverifiable = 3
}

public sealed record StorageEntry(
    string Name,
    StorageEntryKind Kind,
    long Length,
    DateTimeOffset LastWriteUtc);

public enum StorageProbeStatus
{
    Absent = 0,
    Present = 1,

    // Anything other than a confirmed regular file or a confirmed absence: access denied,
    // a missing parent directory, a link, a directory, or a concurrent change.
    Unverifiable = 2
}

public readonly record struct StorageProbe(
    StorageProbeStatus Status,
    long Length,
    DateTimeOffset LastWriteUtc)
{
    public static StorageProbe Absent { get; } = new(StorageProbeStatus.Absent, 0, default);

    public static StorageProbe Unverifiable { get; } =
        new(StorageProbeStatus.Unverifiable, 0, default);

    public static StorageProbe Present(long length, DateTimeOffset lastWriteUtc) =>
        new(StorageProbeStatus.Present, length, lastWriteUtc);
}

public enum ExclusiveOpenResult
{
    Acquired = 0,
    Absent = 1,
    InUse = 2,
    Unverifiable = 3
}

internal readonly record struct StorageEntryFacts(
    bool IsRegularFile,
    uint LinkCount,
    long Length,
    ulong Inode,
    uint DeviceMajor,
    uint DeviceMinor)
{
    // True for two names of one file, or for a name and a handle of it.
    public bool IsSameFile(StorageEntryFacts other) =>
        Inode == other.Inode && DeviceMajor == other.DeviceMajor && DeviceMinor == other.DeviceMinor;
}

// Read-only filesystem inspection for storage maintenance. It never follows links when
// classifying entries and never reads file contents; the only mutation maintenance performs is
// StoredFileRemover's unlink.
public static class StorageInspector
{
    private static readonly EnumerationOptions EntryEnumerationOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.CaseSensitive
    };

    // Throws unless the path is an existing, non-link, enumerable directory.
    public static void VerifyRoot(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            // Also reported when access to the parent is denied.
            throw new DirectoryNotFoundException("A storage area directory does not exist.");
        }

        if (directory.LinkTarget is not null
            || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("A storage area directory is a link.");
        }

        using IEnumerator<FileSystemInfo> enumerator = directory
            .EnumerateFileSystemInfos("*", EntryEnumerationOptions)
            .GetEnumerator();
        _ = enumerator.MoveNext();
    }

    // Streams the immediate entries of a storage area without materializing the directory.
    // Enumeration failures propagate so the whole area is skipped; a failure reading one entry
    // marks only that entry unverifiable. Callers must not mutate the directory while
    // enumerating. An entry that the filter excludes costs no access to the entry itself.
    // The marker of the storage identity is not a stored file, so it is never listed.
    public static IEnumerable<StorageEntry> EnumerateEntries(
        string root,
        Func<ReadOnlySpan<char>, bool>? includeName = null)
    {
        var entries = new FileSystemEnumerable<FileSystemInfo>(
            root,
            (ref FileSystemEntry entry) => entry.ToFileSystemInfo(),
            EntryEnumerationOptions)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !StorageMarker.IsMarkerName(entry.FileName)
                && (includeName is null || includeName(entry.FileName))
        };
        foreach (FileSystemInfo info in entries)
        {
            yield return Describe(info);
        }
    }

    // Reads only the directory, not its entries. Counts exactly the entries that EnumerateEntries lists.
    public static long CountEntries(string root, CancellationToken cancellationToken)
    {
        long count = 0;
        foreach (byte _ in new FileSystemEnumerable<byte>(
            root,
            (ref FileSystemEntry _) => 0,
            EntryEnumerationOptions)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !StorageMarker.IsMarkerName(entry.FileName)
        })
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;
        }

        return count;
    }

    // True when the runtime was configured to skip advisory file locking, in which case an
    // exclusive open proves nothing about other handles.
    public static bool IsFileLockingDisabled()
    {
        if (AppContext.TryGetSwitch("System.IO.DisableFileLocking", out bool disabled) && disabled)
        {
            return true;
        }

        string? environmentValue =
            Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        return environmentValue is not null
            && (environmentValue.Trim() == "1"
                || string.Equals(environmentValue.Trim(), "true", StringComparison.OrdinalIgnoreCase));
    }

    // Opens the file with FileShare.None and returns the handle without reading or writing any
    // content. On Unix .NET takes a non-blocking exclusive flock, which fails while any other
    // handle opened with sharing (such as an active upload's lease) is held.
    //
    // The open is read-write because a read-only open of a FIFO blocks until a writer appears,
    // which would stall the whole maintenance run; a read-write open of a FIFO returns at once
    // on Linux. Anything that is not seekable (FIFOs, sockets, terminals) is then rejected, so
    // only regular files are ever reported as acquired.
    public static ExclusiveOpenResult TryOpenExclusive(string path, out SafeFileHandle? handle)
    {
        handle = null;
        try
        {
            SafeFileHandle opened = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            if (!IsSeekable(opened))
            {
                opened.Dispose();
                return ExclusiveOpenResult.Unverifiable;
            }

            handle = opened;
            return ExclusiveOpenResult.Acquired;
        }
        catch (FileNotFoundException)
        {
            return ExclusiveOpenResult.Absent;
        }
        catch (UnauthorizedAccessException)
        {
            return ExclusiveOpenResult.Unverifiable;
        }
        catch (DirectoryNotFoundException)
        {
            return ExclusiveOpenResult.Unverifiable;
        }
        catch (IOException)
        {
            // A sharing violation: another handle holds the file.
            return ExclusiveOpenResult.InUse;
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            return ExclusiveOpenResult.Unverifiable;
        }
    }

    public static StorageProbe Probe(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return StorageProbe.Absent;
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            // Includes DirectoryNotFoundException: a missing parent is not confirmed absence.
            return StorageProbe.Unverifiable;
        }

        if (IsLinkOrDirectory(attributes))
        {
            return StorageProbe.Unverifiable;
        }

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists
                || IsLinkOrDirectory(file.Attributes)
                || file.LinkTarget is not null
                || !IsSingleLinkRegularFile(path))
            {
                return StorageProbe.Unverifiable;
            }

            return StorageProbe.Present(file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            return StorageProbe.Unverifiable;
        }
    }

    private static StorageEntry Describe(FileSystemInfo info)
    {
        string name = info.Name;
        try
        {
            FileAttributes attributes = info.Attributes;
            if ((int)attributes == -1)
            {
                // FileSystemInfo reports -1 when the entry vanished or could not be read.
                return Unverifiable(name);
            }

            if (info.LinkTarget is not null || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return new StorageEntry(name, StorageEntryKind.SymbolicLink, 0, default);
            }

            if (attributes.HasFlag(FileAttributes.Directory) || info is not FileInfo file)
            {
                return new StorageEntry(name, StorageEntryKind.Directory, 0, default);
            }

            if (!IsSingleLinkRegularFile(info.FullName))
            {
                // FIFOs, sockets, and device nodes look like zero-length files through the
                // framework attributes, and hard-linked files share their bytes with another
                // name; they are reported and never acted on.
                return Unverifiable(name);
            }

            return new StorageEntry(
                name,
                StorageEntryKind.RegularFile,
                file.Length,
                file.LastWriteTimeUtc);
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            return Unverifiable(name);
        }
    }

    private static bool IsSeekable(SafeFileHandle handle)
    {
        try
        {
            _ = RandomAccess.GetLength(handle);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    // True when the entry itself (not a link target) is a regular file with exactly one hard
    // link. On Linux this reads the type and link count with statx(AT_SYMLINK_NOFOLLOW), whose
    // structure layout is identical on every architecture. A hard-linked file is excluded
    // because removing one name would not remove its bytes. Any failure, including a vanished
    // entry, returns false so the entry is treated as unverifiable. Other platforms are not
    // deployment targets and get no equivalent guarantee.
    internal static bool IsSingleLinkRegularFile(string path) =>
        !OperatingSystem.IsLinux()
        || DescribeEntry(path) is { IsRegularFile: true, LinkCount: 1 };

    // Facts about the entry itself, not about a link target. Linux only. Returns null when they
    // cannot be read, which includes a missing entry.
    internal static StorageEntryFacts? DescribeEntry(string path) => DescribePath(path, AtSymlinkNoFollow);

    // The same facts about the target if the path is a link.
    internal static StorageEntryFacts? DescribeTarget(string path) => DescribePath(path, flags: 0);

    private static StorageEntryFacts? DescribePath(string path, int flags)
    {
        byte[] buffer = new byte[StatxBufferSize];
        try
        {
            return Statx(AtFdCwd, path, flags, StatxFacts, buffer) == 0
                ? ReadFacts(buffer)
                : null;
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    // The same facts for a file that is already open, so they cannot belong to an entry that was
    // swapped in later. Linux only. Returns null when they cannot be read.
    internal static StorageEntryFacts? DescribeHandle(SafeFileHandle handle)
    {
        byte[] buffer = new byte[StatxBufferSize];
        try
        {
            return Statx(handle, string.Empty, AtEmptyPath, StatxFacts, buffer) == 0
                ? ReadFacts(buffer)
                : null;
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static StorageEntryFacts? ReadFacts(byte[] buffer)
    {
        // statx fields are in native byte order.
        uint returnedMask = BitConverter.ToUInt32(buffer, StatxMaskOffset);
        if ((returnedMask & StatxFacts) != StatxFacts)
        {
            return null;
        }

        ushort mode = BitConverter.ToUInt16(buffer, StatxModeOffset);
        return new StorageEntryFacts(
            (mode & FileTypeMask) == RegularFileType,
            BitConverter.ToUInt32(buffer, StatxNlinkOffset),
            BitConverter.ToInt64(buffer, StatxSizeOffset),
            BitConverter.ToUInt64(buffer, StatxInodeOffset),
            BitConverter.ToUInt32(buffer, StatxDeviceMajorOffset),
            BitConverter.ToUInt32(buffer, StatxDeviceMinorOffset));
    }

    // The device number of the filesystem that holds the path, following links. Linux only.
    // Throws when it cannot be read.
    internal static string GetDeviceId(string path)
    {
        byte[] buffer = new byte[StatxBufferSize];
        if (Statx(AtFdCwd, path, flags: 0, mask: StatxType, buffer) != 0)
        {
            throw new IOException("The filesystem of a storage area could not be identified.");
        }

        uint major = BitConverter.ToUInt32(buffer, StatxDeviceMajorOffset);
        uint minor = BitConverter.ToUInt32(buffer, StatxDeviceMinorOffset);
        return $"{major}:{minor}";
    }

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxNlink = 0x4;
    private const uint StatxInode = 0x100;
    private const uint StatxSize = 0x200;
    private const uint StatxFacts = StatxType | StatxNlink | StatxInode | StatxSize;
    private const int StatxNlinkOffset = 16;
    private const int StatxBufferSize = 256;
    private const int StatxMaskOffset = 0;
    private const int StatxModeOffset = 28;
    private const int StatxInodeOffset = 32;
    private const int StatxSizeOffset = 40;
    private const int StatxDeviceMajorOffset = 136;
    private const int StatxDeviceMinorOffset = 140;
    private const int FileTypeMask = 0xF000;
    private const int RegularFileType = 0x8000;

    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Statx(
        int directoryDescriptor,
        string path,
        int flags,
        uint mask,
        [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Statx(
        SafeFileHandle handle,
        string path,
        int flags,
        uint mask,
        [Out] byte[] buffer);

    private static StorageEntry Unverifiable(string name) =>
        new(name, StorageEntryKind.Unverifiable, 0, default);

    private static bool IsLinkOrDirectory(FileAttributes attributes) =>
        attributes.HasFlag(FileAttributes.ReparsePoint)
        || attributes.HasFlag(FileAttributes.Directory);

    private static bool IsInspectionFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException;
}
