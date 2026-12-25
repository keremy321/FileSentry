using System.Runtime.Versioning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.UnitTests;

public sealed class StorageInspectorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-inspector-tests",
        Guid.NewGuid().ToString("N"));

    public StorageInspectorTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void Probe_PresentFile_ReportsLengthAndTimestamp()
    {
        string path = CreateFile("present.bin", 5);
        var lastWrite = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, lastWrite);

        StorageProbe probe = StorageInspector.Probe(path);

        Assert.Equal(StorageProbeStatus.Present, probe.Status);
        Assert.Equal(5, probe.Length);
        Assert.Equal(new DateTimeOffset(lastWrite), probe.LastWriteUtc);
    }

    [Fact]
    public void Probe_MissingFile_IsAbsent()
    {
        Assert.Equal(
            StorageProbeStatus.Absent,
            StorageInspector.Probe(Path.Combine(_root, "missing.bin")).Status);
    }

    [Fact]
    public void Probe_MissingParent_IsUnverifiable()
    {
        Assert.Equal(
            StorageProbeStatus.Unverifiable,
            StorageInspector.Probe(Path.Combine(_root, "missing-directory", "file.bin")).Status);
    }

    [Fact]
    public void Probe_Directory_IsUnverifiable()
    {
        string directory = Path.Combine(_root, "directory");
        Directory.CreateDirectory(directory);

        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(directory).Status);
    }

    [Fact]
    public void Probe_LinkToExistingFile_IsUnverifiable()
    {
        if (!CanCreateSymbolicLinks())
        {
            return;
        }

        string target = CreateFile("target.bin", 3);
        string link = Path.Combine(_root, "link.bin");
        File.CreateSymbolicLink(link, target);

        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(link).Status);
    }

    [Fact]
    public void Probe_DanglingLink_IsUnverifiable()
    {
        if (!CanCreateSymbolicLinks())
        {
            return;
        }

        string link = Path.Combine(_root, "dangling.bin");
        File.CreateSymbolicLink(link, Path.Combine(_root, "does-not-exist.bin"));

        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(link).Status);
    }

    [Fact]
    public void Probe_AccessDeniedDirectory_IsUnverifiable()
    {
        if (!CanUsePosixPermissions())
        {
            return;
        }

        string directory = Path.Combine(_root, "locked");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "retained.bin");
        File.WriteAllBytes(path, [1]);
        File.SetUnixFileMode(directory, UnixFileMode.None);

        try
        {
            Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(path).Status);
        }
        finally
        {
            RestoreDirectoryMode(directory);
        }
    }

    [Fact]
    public void EnumerateEntries_ClassifiesWithoutFollowingLinks()
    {
        string file = CreateFile("file.bin", 4);
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc));
        string directory = Path.Combine(_root, "directory");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "nested.bin"), [1]);
        CreateFile(".hidden", 1);
        bool links = CanCreateSymbolicLinks();
        if (links)
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "directory-link"), directory);
            File.CreateSymbolicLink(Path.Combine(_root, "file-link"), file);
        }

        Dictionary<string, StorageEntry> entries = StorageInspector
            .EnumerateEntries(_root)
            .ToDictionary(entry => entry.Name, StringComparer.Ordinal);

        Assert.Equal(StorageEntryKind.RegularFile, entries["file.bin"].Kind);
        Assert.Equal(4, entries["file.bin"].Length);
        Assert.Equal(
            new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero),
            entries["file.bin"].LastWriteUtc);
        Assert.Equal(StorageEntryKind.Directory, entries["directory"].Kind);
        Assert.Equal(StorageEntryKind.RegularFile, entries[".hidden"].Kind);
        Assert.DoesNotContain("nested.bin", entries.Keys);
        if (links)
        {
            Assert.Equal(StorageEntryKind.SymbolicLink, entries["directory-link"].Kind);
            Assert.Equal(StorageEntryKind.SymbolicLink, entries["file-link"].Kind);
        }

        Assert.Equal(links ? 5 : 3, entries.Count);
    }

    [Fact]
    public void EnumerateEntries_AppliesTheFilterToNames_AndTheCountIncludesEverything()
    {
        CreateFile("a.bin", 1);
        CreateFile(".hidden", 1);
        Directory.CreateDirectory(Path.Combine(_root, "b"));

        Assert.Equal(
            ["a.bin", "b"],
            StorageInspector.EnumerateEntries(_root, name => name[0] != '.')
                .Select(entry => entry.Name)
                .Order(StringComparer.Ordinal));
        Assert.Equal(3, StorageInspector.CountEntries(_root, CancellationToken.None));
    }

    [Fact]
    public void EnumerateEntries_IsLazy()
    {
        for (int index = 0; index < 10; index++)
        {
            CreateFile($"entry-{index}.bin", 1);
        }

        using IEnumerator<StorageEntry> enumerator = StorageInspector
            .EnumerateEntries(_root)
            .GetEnumerator();

        Assert.True(enumerator.MoveNext());
        Assert.Equal(StorageEntryKind.RegularFile, enumerator.Current.Kind);
    }

    [Fact]
    public void VerifyRoot_AcceptsReadableDirectory()
    {
        StorageInspector.VerifyRoot(_root);
    }

    [Fact]
    public void VerifyRoot_RejectsMissingDirectory()
    {
        Assert.ThrowsAny<IOException>(
            () => StorageInspector.VerifyRoot(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void VerifyRoot_RejectsLinkedDirectory()
    {
        if (!CanCreateSymbolicLinks())
        {
            return;
        }

        string target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        string link = Path.Combine(_root, "linked-root");
        Directory.CreateSymbolicLink(link, target);

        Assert.ThrowsAny<IOException>(() => StorageInspector.VerifyRoot(link));
    }

    [Fact]
    public void VerifyRoot_RejectsUnreadableDirectory()
    {
        if (!CanUsePosixPermissions())
        {
            return;
        }

        string directory = Path.Combine(_root, "unreadable");
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, UnixFileMode.None);

        try
        {
            Exception? exception = Record.Exception(() => StorageInspector.VerifyRoot(directory));
            Assert.True(exception is IOException or UnauthorizedAccessException);
        }
        finally
        {
            RestoreDirectoryMode(directory);
        }
    }

    [Fact]
    public void TryOpenExclusive_FailsWhileSharedLeaseIsHeld()
    {
        if (StorageInspector.IsFileLockingDisabled())
        {
            return;
        }

        string path = CreateFile("leased.tmp", 2);
        using (SafeFileHandle lease = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(
                ExclusiveOpenResult.InUse,
                StorageInspector.TryOpenExclusive(path, out SafeFileHandle? handle));
            Assert.Null(handle);
        }

        Assert.Equal(
            ExclusiveOpenResult.Acquired,
            StorageInspector.TryOpenExclusive(path, out SafeFileHandle? acquired));
        using (acquired)
        {
            Assert.NotNull(acquired);
        }
    }

    [Fact]
    public void TryOpenExclusive_FailsWhileUploadWriterIsOpen()
    {
        if (StorageInspector.IsFileLockingDisabled())
        {
            return;
        }

        string path = Path.Combine(_root, "writing.tmp");
        using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer.WriteByte(1);
        writer.Flush();

        Assert.Equal(
            ExclusiveOpenResult.InUse,
            StorageInspector.TryOpenExclusive(path, out SafeFileHandle? handle));
        Assert.Null(handle);
    }

    [Fact]
    public async Task TryOpenExclusive_Fifo_IsUnverifiable_WithoutBlocking()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = Path.Combine(_root, "pipe.tmp");
        Assert.Equal(0, MakeFifo(path, 0x180));

        // A read-only open of a FIFO would block until a writer appears.
        Task<ExclusiveOpenResult> open = Task.Run(() =>
        {
            ExclusiveOpenResult result = StorageInspector.TryOpenExclusive(path, out SafeFileHandle? handle);
            handle?.Dispose();
            return result;
        });
        Task completed = await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(open, completed);
        Assert.Equal(ExclusiveOpenResult.Unverifiable, await open);
    }

    [Fact]
    public void SpecialFiles_AreUnverifiable_InProbeAndEnumeration()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string fifo = Path.Combine(_root, "pipe.quarantine");
        Assert.Equal(0, MakeFifo(fifo, 0x180));
        string regular = CreateFile("regular.quarantine", 3);
        string empty = CreateFile("empty.quarantine", 0);

        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(fifo).Status);
        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe("/dev/null").Status);
        Assert.Equal(StorageProbeStatus.Present, StorageInspector.Probe(regular).Status);
        Assert.Equal(StorageProbeStatus.Present, StorageInspector.Probe(empty).Status);
        Dictionary<string, StorageEntryKind> kinds = StorageInspector.EnumerateEntries(_root)
            .ToDictionary(entry => entry.Name, entry => entry.Kind);
        Assert.Equal(StorageEntryKind.Unverifiable, kinds["pipe.quarantine"]);
        Assert.Equal(StorageEntryKind.RegularFile, kinds["regular.quarantine"]);
        Assert.Equal(StorageEntryKind.RegularFile, kinds["empty.quarantine"]);
    }

    [Fact]
    public void HardLinkedFiles_AreUnverifiable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // Removing one name of a hard-linked file would not remove its bytes.
        string original = CreateFile("original.quarantine", 3);
        string linked = Path.Combine(_root, "linked.quarantine");
        Assert.Equal(0, MakeHardLink(original, linked));

        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(original).Status);
        Assert.Equal(StorageProbeStatus.Unverifiable, StorageInspector.Probe(linked).Status);

        File.Delete(linked);
        Assert.Equal(StorageProbeStatus.Present, StorageInspector.Probe(original).Status);
    }

    [Fact]
    public void TryOpenExclusive_MissingFile_IsAbsent()
    {
        Assert.Equal(
            ExclusiveOpenResult.Absent,
            StorageInspector.TryOpenExclusive(Path.Combine(_root, "missing.tmp"), out _));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateFile(string name, int length)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    // POSIX permission bits do not restrict Windows ACLs or the root user.
    [UnsupportedOSPlatformGuard("windows")]
    private static bool CanUsePosixPermissions() =>
        !OperatingSystem.IsWindows() && Environment.UserName != "root";

    private static bool CanCreateSymbolicLinks() => !OperatingSystem.IsWindows();

    [UnsupportedOSPlatform("windows")]
    private static void RestoreDirectoryMode(string directory)
    {
        File.SetUnixFileMode(
            directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [System.Runtime.InteropServices.DllImport(
        "libc",
        EntryPoint = "mkfifo",
        SetLastError = true,
        CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern int MakeFifo(string path, uint mode);

    [System.Runtime.InteropServices.DllImport(
        "libc",
        EntryPoint = "link",
        SetLastError = true,
        CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern int MakeHardLink(string existingPath, string newPath);
}
