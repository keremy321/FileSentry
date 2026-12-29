using System.IO.Compression;
using System.Text;
using FileSentry.Api.Application.Files;

namespace FileSentry.UnitTests;

public sealed class FileFormatValidatorTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"filesentry-format-tests-{Guid.NewGuid():N}");
    private readonly FileFormatValidator _validator = new();

    public FileFormatValidatorTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Theory]
    [InlineData("pdf", SupportedFileFormat.Pdf)]
    [InlineData("png", SupportedFileFormat.Png)]
    [InlineData("jpeg", SupportedFileFormat.Jpeg)]
    public async Task ValidateAsync_RecognizesSupportedSignatures(
        string sample,
        SupportedFileFormat expectedFormat)
    {
        byte[] content = sample switch
        {
            "pdf" => "%PDF-1.7\n%%EOF\n"u8.ToArray(),
            "png" => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            "jpeg" => [0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xD9],
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        };
        string path = await WriteAsync(content);

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.True(result.IsStructurallyValid);
        Assert.Equal(expectedFormat, result.DetectedFormat);
    }

    [Fact]
    public async Task ValidateAsync_ValidWordOpenXmlPackage_RecognizesDocx()
    {
        string path = await WriteDocxAsync();

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.True(result.IsStructurallyValid);
        Assert.True(result.IsZipContainer);
        Assert.Equal(SupportedFileFormat.Docx, result.DetectedFormat);
    }

    [Fact]
    public async Task ValidateAsync_GenericZip_IsNotAcceptedAsDocx()
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        await using (FileStream stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            AddEntry(archive, "payload.txt", "not a Word package");
        }

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.False(result.IsStructurallyValid);
        Assert.True(result.IsZipContainer);
        Assert.Null(result.DetectedFormat);
    }

    // ZipStructureTests has all cases.
    [Fact]
    public async Task ValidateAsync_DocxWithAnotherMethodInAHeader_IsNotAccepted()
    {
        string path = await WriteDocxAsync();
        byte[] content = await File.ReadAllBytesAsync(path);
        content[8] = 14;
        await File.WriteAllBytesAsync(path, content);

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.False(result.IsStructurallyValid);
        Assert.True(result.IsZipContainer);
    }

    // The upload, the release of a waiting file, and the command for the stored files all use this result.
    [Fact]
    public async Task ValidateAsync_DocxWithTooMuchContent_IsNotAccepted()
    {
        string path = await WriteDocxAsync();
        await using (FileStream stream = File.Open(path, FileMode.Open))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update))
        {
            for (int index = 0; index < 4; index++)
            {
                await using Stream part = archive.CreateEntry($"word/media/{index}.bin").Open();
                await part.WriteAsync(new byte[100 * 1024 * 1024]);
            }
        }

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.False(result.IsStructurallyValid);
        Assert.True(result.IsZipContainer);
    }

    [Fact]
    public async Task ValidateAsync_MalformedSignature_IsRejected()
    {
        string path = await WriteAsync("not a supported file"u8.ToArray());

        FileFormatValidationResult result = await ValidateAsync(path);

        Assert.False(result.IsStructurallyValid);
        Assert.Null(result.DetectedFormat);
    }

    // The path is only a name. What counts is the file that was received and will be stored.
    [Theory]
    [InlineData("pdf")]
    [InlineData("docx")]
    public async Task ValidateAsync_ReadsTheOpenFile_AlsoWhenItsNameBelongsToAnotherFile(string sample)
    {
        string path = sample == "docx"
            ? await WriteDocxAsync()
            : await WriteAsync("%PDF-1.7\n%%EOF\n"u8.ToArray());
        await using FileStream content = Open(path);
        File.Move(path, path + ".moved");
        await File.WriteAllTextAsync(path, "other");
        // An earlier read left the position anywhere.
        content.Position = 5;

        FileFormatValidationResult result = await _validator.ValidateAsync(content, default);

        Assert.True(result.IsStructurallyValid);
        Assert.Equal(sample == "docx" ? SupportedFileFormat.Docx : SupportedFileFormat.Pdf, result.DetectedFormat);
        // Still open, because the same handle is copied to quarantine afterwards.
        content.Position = 0;
        byte[] actual = new byte[content.Length];
        await content.ReadExactlyAsync(actual);
        Assert.Equal(await File.ReadAllBytesAsync(path + ".moved"), actual);
    }

    // Some reads then go to impossible places, which must not look like an error of the disk.
    [Fact]
    public async Task ValidateAsync_DamagedDocx_IsAnInvalidFile()
    {
        byte[] content = await File.ReadAllBytesAsync(await WriteDocxAsync());
        for (int length = 4; length < content.Length; length++)
        {
            Assert.False((await ValidateAsync(await WriteAsync(content[..length]))).IsStructurallyValid);
        }

        // In the fields of the end record and of the list, which name places in the file.
        int listOffset = content.AsSpan().IndexOf("PK\x01\x02"u8);
        for (int index = listOffset; index < content.Length; index++)
        {
            foreach (byte value in new byte[] { 0, 0x7F, 0x80, 0xFF })
            {
                byte[] damaged = [.. content];
                damaged[index] = value;
                // Some bytes do not matter, so only an exception would be wrong.
                await ValidateAsync(await WriteAsync(damaged));
            }
        }
    }

    // Otherwise a good file would be rejected forever because of a disk that fails for a moment.
    [Fact]
    public async Task ValidateAsync_ErrorOfTheDisk_IsNeverAnInvalidFile()
    {
        string path = await WriteDocxAsync(new string('x', 100_000));
        int reads;
        await using (var content = new FailingFileStream(path, failingRead: int.MaxValue))
        {
            Assert.True((await _validator.ValidateAsync(content, default)).IsStructurallyValid);
            reads = content.Reads;
        }

        Assert.True(reads > 10, $"{reads} reads");
        for (int failingRead = 1; failingRead <= reads; failingRead++)
        {
            await using var content = new FailingFileStream(path, failingRead);
            IOException exception = await Assert.ThrowsAsync<IOException>(() => _validator.ValidateAsync(content, default));
            Assert.Equal(FailingFileStream.Error, exception.HResult);
        }
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private async Task<FileFormatValidationResult> ValidateAsync(string path)
    {
        await using FileStream content = Open(path);
        return await _validator.ValidateAsync(content, default);
    }

    // Unbuffered, like the open temp file of an upload.
    private static FileStream Open(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        bufferSize: 0);

    private async Task<string> WriteDocxAsync(string? other = null)
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        await using (FileStream stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            AddEntry(archive, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml" />
                </Types>
                """);
            AddEntry(archive, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml" />
                </Relationships>
                """);
            AddEntry(archive, "word/document.xml", """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body /></w:document>
                """);
            if (other is not null)
            {
                AddEntry(archive, "word/other.txt", other);
            }
        }

        return path;
    }

    private async Task<string> WriteAsync(byte[] content)
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(path, content);
        return path;
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }
}
