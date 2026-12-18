using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.UnitTests;

public sealed class StoredFileRemoverTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-remover-tests",
        Guid.NewGuid().ToString("N"));

    public StoredFileRemoverTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void DeleteAndConfirmAbsent_RemovesExistingFiles()
    {
        string first = CreateFile("first.bin");
        string second = CreateFile("second.bin");

        StoredFileRemover.DeleteAndConfirmAbsent(first, second);

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void DeleteAndConfirmAbsent_AcceptsMissingFileInExistingDirectory()
    {
        StoredFileRemover.DeleteAndConfirmAbsent(Path.Combine(_root, "missing.bin"));
    }

    [Fact]
    public void DeleteAndConfirmAbsent_ThrowsWhenTheParentDirectoryIsMissing()
    {
        // A renamed, unmounted, or replaced storage area proves nothing about where the bytes
        // are, so it must never count as confirmed absence (which would release quota).
        Exception? exception = Record.Exception(() => StoredFileRemover.DeleteAndConfirmAbsent(
            Path.Combine(_root, "missing-directory", "missing.bin")));

        Assert.IsAssignableFrom<IOException>(exception);
    }

    [Fact]
    public void DeleteAndConfirmAbsent_ThrowsWhenTheParentIsALink()
    {
        // A storage area replaced by a link to an empty directory must not confirm absence.
        string target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        string area = Path.Combine(_root, "area");
        Directory.CreateSymbolicLink(area, target);

        Exception? exception = Record.Exception(() => StoredFileRemover.DeleteAndConfirmAbsent(
            Path.Combine(area, "missing.bin")));

        Assert.IsAssignableFrom<IOException>(exception);
    }

    [Fact]
    public void DeleteAndConfirmAbsent_NeverDeletesThroughALinkParent()
    {
        // The link target holds a file with the same name: it must survive.
        string target = Path.Combine(_root, "foreign");
        Directory.CreateDirectory(target);
        string foreignFile = Path.Combine(target, "stored.bin");
        File.WriteAllBytes(foreignFile, [1, 2, 3]);
        string area = Path.Combine(_root, "redirected");
        Directory.CreateSymbolicLink(area, target);

        Exception? exception = Record.Exception(() => StoredFileRemover.DeleteAndConfirmAbsent(
            Path.Combine(area, "stored.bin")));

        Assert.IsAssignableFrom<IOException>(exception);
        Assert.True(File.Exists(foreignFile));
    }

    [Fact]
    public void DeleteAndConfirmAbsent_DeletesNothingWhenAnyParentIsMissing()
    {
        string first = CreateFile("first.bin");

        Exception? exception = Record.Exception(() => StoredFileRemover.DeleteAndConfirmAbsent(
            first,
            Path.Combine(_root, "renamed-area", "second.bin")));

        Assert.IsAssignableFrom<IOException>(exception);
        Assert.True(File.Exists(first));
    }

    [Fact]
    public void DeleteAndConfirmAbsent_ThrowsWhenDirectoryAccessIsDenied()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            // POSIX permission bits do not restrict Windows ACLs or the root user.
            return;
        }

        string directory = Path.Combine(_root, "locked");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "retained.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetUnixFileMode(directory, UnixFileMode.None);

        try
        {
            // File.Exists reports false here, which previously let retained bytes be
            // recorded as deleted and released from the owner's storage quota.
            Assert.False(File.Exists(path));
            Exception? exception = Record.Exception(
                () => StoredFileRemover.DeleteAndConfirmAbsent(path));
            // Both callers treat exactly these exception types as "bytes still retained".
            Assert.True(exception is IOException or UnauthorizedAccessException);
        }
        finally
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.True(File.Exists(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateFile(string name)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }
}
