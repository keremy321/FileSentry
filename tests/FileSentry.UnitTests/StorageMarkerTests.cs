using System.Diagnostics;
using System.Text;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Win32.SafeHandles;

namespace FileSentry.UnitTests;

public sealed class StorageMarkerTests : IDisposable
{
    private static readonly Guid Id = Guid.NewGuid();

    private readonly string _area = Path.Combine(
        Path.GetTempPath(), "filesentry-marker-tests", Guid.NewGuid().ToString("N"));

    public StorageMarkerTests() => Directory.CreateDirectory(_area);

    private string MarkerPath => Path.Combine(_area, StorageMarker.FileName);

    public void Dispose() => Directory.Delete(_area, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreatedMarker_Matches_AndLeavesNothingElse(bool unnamedFiles)
    {
        // Left by a crash of the way without unnamed files.
        if (!unnamedFiles)
        {
            File.WriteAllText(Path.Combine(_area, StorageMarker.TemporaryFileName), "unfinished");
        }

        StorageMarker.Create(_area, StorageArea.Clean, Id, unnamedFiles ? StorageDisk.Default : new NoUnnamedFiles());

        Assert.Equal(StorageMarkerStatus.Matches, StorageMarker.Read(_area, StorageArea.Clean, Id));
        Assert.Equal([MarkerPath], Directory.GetFileSystemEntries(_area));
        Assert.Empty(StorageInspector.EnumerateEntries(_area));
    }

    [Fact]
    public void OtherInstallationOrArea_IsForeign()
    {
        StorageMarker.Create(_area, StorageArea.Clean, Id, StorageDisk.Default);

        Assert.Equal(StorageMarkerStatus.Foreign, StorageMarker.Read(_area, StorageArea.Clean, Guid.NewGuid()));
        Assert.Equal(StorageMarkerStatus.Foreign, StorageMarker.Read(_area, StorageArea.Quarantine, Id));
        Assert.Equal(StorageMarkerStatus.Foreign, StorageMarker.Read(_area, StorageArea.Clean, null));
    }

    [Fact]
    public void MissingMarker_AndMissingArea_AreDifferent()
    {
        Assert.Equal(StorageMarkerStatus.Missing, StorageMarker.Read(_area, StorageArea.Clean, Id));
        Assert.Equal(
            StorageMarkerStatus.Unreadable,
            StorageMarker.Read(Path.Combine(_area, "gone"), StorageArea.Clean, Id));
    }

    [Fact]
    public void AnyOtherContent_IsUnreadable()
    {
        string valid = Encoding.ASCII.GetString(StorageMarker.Format(StorageArea.Clean, Id));
        foreach (string content in new[]
        {
            "",
            valid[..^1],
            valid[..20],
            valid + "\n",
            valid + new string('x', 1000),
            " " + valid,
            valid.Replace("\n", "\r\n"),
            valid.Replace("storage 1", "storage 2"),
            valid.Replace("clean", "Clean"),
            valid.Replace("clean", "records"),
            valid.Replace(Id.ToString("N"), Id.ToString("D")),
            valid.Replace(Id.ToString("N"), new string('A', 32))
        })
        {
            File.WriteAllText(MarkerPath, content);
            Assert.Equal(StorageMarkerStatus.Unreadable, StorageMarker.Read(_area, StorageArea.Clean, Id));
        }
    }

    [Fact]
    public async Task LinksAndSpecialFiles_AreNeverFollowedOrOpened()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string other = Path.Combine(_area, "other");
        await File.WriteAllBytesAsync(other, StorageMarker.Format(StorageArea.Clean, Id));

        File.CreateSymbolicLink(MarkerPath, other);
        Assert.Equal(StorageMarkerStatus.Unreadable, StorageMarker.Read(_area, StorageArea.Clean, Id));

        File.Delete(MarkerPath);
        await RunAsync("ln", other, MarkerPath);
        Assert.Equal(StorageMarkerStatus.Unreadable, StorageMarker.Read(_area, StorageArea.Clean, Id));

        File.Delete(MarkerPath);
        await RunAsync("mkfifo", MarkerPath);
        Assert.Equal(StorageMarkerStatus.Unreadable, StorageMarker.Read(_area, StorageArea.Clean, Id));

        File.Delete(MarkerPath);
        Directory.CreateDirectory(MarkerPath);
        Assert.Equal(StorageMarkerStatus.Unreadable, StorageMarker.Read(_area, StorageArea.Clean, Id));
    }

    // Two installations that use the same storage at the same time: the first marker stays.
    [Fact]
    public void ExistingMarker_IsNotReplaced()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        StorageMarker.Create(_area, StorageArea.Clean, Id, StorageDisk.Default);

        Assert.Throws<IOException>(
            () => StorageMarker.Create(_area, StorageArea.Clean, Guid.NewGuid(), StorageDisk.Default));

        Assert.Equal(StorageMarkerStatus.Matches, StorageMarker.Read(_area, StorageArea.Clean, Id));
    }

    private static async Task RunAsync(string command, params string[] arguments)
    {
        using Process process = Process.Start(command, arguments);
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class NoUnnamedFiles : StorageDisk
    {
        public override SafeFileHandle? TryCreateUnnamedFile(string directory) => null;
    }
}
