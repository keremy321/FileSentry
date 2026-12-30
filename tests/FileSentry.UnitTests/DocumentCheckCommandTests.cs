using System.IO.Compression;
using System.Text;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class DocumentCheckCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"filesentry-check-tests-{Guid.NewGuid():N}");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ValidFiles_AreNotListed()
    {
        Store("clean", CreateDocx());
        Store("clean", "%PDF-1.7\n%%EOF\n"u8.ToArray());
        File.WriteAllText(Path.Combine(_root, "clean", "unknown"), "not a stored file");

        (int exitCode, string output) = await RunAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal("Checked files: 2\nFiles with a problem: 0\nFiles that could not be checked: 0\n", output);
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("quarantine")]
    public async Task DocumentThatWouldNotBeAcceptedNow_IsListed(string area)
    {
        byte[] content = CreateDocx();
        content[8] = 14;
        string name = Store(area, content);
        Store("clean", CreateDocx());

        (int exitCode, string output) = await RunAsync();

        Assert.Equal(1, exitCode);
        Assert.Equal(
            $"{area}/{name}: not a valid document\nChecked files: 2\nFiles with a problem: 1\nFiles that could not be checked: 0\n",
            output);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, area, name)));
    }

    // It must not look like a complete check.
    [Fact]
    public async Task FileThatCannotBeRead_IsAnError()
    {
        string name = $"{Guid.NewGuid():N}.quarantine";
        Directory.CreateDirectory(Path.Combine(_root, "clean", name));

        (int exitCode, string output) = await RunAsync();

        Assert.Equal(2, exitCode);
        Assert.Contains($"clean/{name}: not readable\n", output, StringComparison.Ordinal);
        Assert.Contains("Files that could not be checked: 1\n", output, StringComparison.Ordinal);
    }

    // The operator may delete a file that is not a valid document, so an error of the disk must not look like one.
    [Fact]
    public async Task ErrorOfTheDiskInADocument_IsNotAnInvalidDocument()
    {
        string path = Path.Combine(_root, "clean", Store("clean", CreateDocx()));
        DocumentCheckCommand command = CreateCommand();

        await using (var content = new FailingFileStream(path, failingRead: int.MaxValue))
        {
            Assert.Equal(DocumentCheckCommand.CheckResult.Valid, await command.CheckAsync(content, default));
        }

        await using (var content = new FailingFileStream(path, failingRead: 3))
        {
            Assert.Equal(DocumentCheckCommand.CheckResult.Unreadable, await command.CheckAsync(content, default));
        }
    }

    // The API can run during the check.
    [Fact]
    public async Task FileThatIsReleasedDuringTheCheck_IsNotMissed()
    {
        byte[] content = CreateDocx();
        content[8] = 14;
        string[] names = [Store("quarantine", content), Store("quarantine", content)];
        Directory.CreateDirectory(Path.Combine(_root, "clean"));
        using var output = new ActingWriter(line =>
        {
            // After the first of the two was checked, the other one moves.
            string other = names.Single(name => !line.Contains(name, StringComparison.Ordinal));
            File.Move(Path.Combine(_root, "quarantine", other), Path.Combine(_root, "clean", other));
        });

        int exitCode = await CreateCommand().RunAsync(output, default);

        Assert.Equal(1, exitCode);
        Assert.All(names, name => Assert.Contains(name, output.ToString(), StringComparison.Ordinal));
        Assert.EndsWith(
            "Checked files: 2\nFiles with a problem: 2\nFiles that could not be checked: 0\n",
            output.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileThatIsDeletedDuringTheCheck_IsSkipped()
    {
        byte[] content = CreateDocx();
        content[8] = 14;
        string[] names = [Store("clean", content), Store("clean", content)];
        using var output = new ActingWriter(line => File.Delete(
            Path.Combine(_root, "clean", names.Single(name => !line.Contains(name, StringComparison.Ordinal)))));

        int exitCode = await CreateCommand().RunAsync(output, default);

        Assert.Equal(1, exitCode);
        Assert.EndsWith(
            "Checked files: 1\nFiles with a problem: 1\nFiles that could not be checked: 0\n",
            output.ToString(),
            StringComparison.Ordinal);
    }

    // The other directory is still checked.
    [Theory]
    [InlineData("clean", "quarantine")]
    [InlineData("quarantine", "clean")]
    public async Task DirectoryThatCannotBeRead_IsAnErrorInOneLine(string area, string other)
    {
        Store(other, CreateDocx());
        DocumentCheckCommand command = CreateCommand();
        Directory.Delete(Path.Combine(_root, area));
        using var output = new StringWriter { NewLine = "\n" };

        int exitCode = await command.RunAsync(output, default);

        Assert.Equal(2, exitCode);
        Assert.Equal(
            $"{area}: the directory is not readable\nChecked files: 1\nFiles with a problem: 0\nFiles that could not be checked: 1\n",
            output.ToString());
    }

    private async Task<(int ExitCode, string Output)> RunAsync()
    {
        using var output = new StringWriter { NewLine = "\n" };
        int exitCode = await CreateCommand().RunAsync(output, default);
        return (exitCode, output.ToString());
    }

    private DocumentCheckCommand CreateCommand() => new(
        new StoragePathProvider(Options.Create(new StorageOptions { RootPath = _root }), new TestEnvironment(_root)),
        new FileFormatValidator());

    private string Store(string area, byte[] content)
    {
        string name = $"{Guid.NewGuid():N}.quarantine";
        Directory.CreateDirectory(Path.Combine(_root, area));
        File.WriteAllBytes(Path.Combine(_root, area, name), content);
        return name;
    }

    private static byte[] CreateDocx()
    {
        using var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in new[]
            {
                ("[Content_Types].xml", """
                    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                      <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml" />
                    </Types>
                    """),
                ("_rels/.rels", """
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml" />
                    </Relationships>
                    """),
                ("word/document.xml", """
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body /></w:document>
                    """)
            })
            {
                using Stream stream = archive.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return file.ToArray();
    }

    // Does something after the first line.
    private sealed class ActingWriter(Action<string> act) : StringWriter
    {
        private bool _hasActed;

        public override async Task WriteLineAsync(string? value)
        {
            await WriteAsync(value + "\n");
            if (!_hasActed)
            {
                _hasActed = true;
                act(value!);
            }
        }
    }

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "Test";

        public string ContentRootPath { get; set; } = root;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
