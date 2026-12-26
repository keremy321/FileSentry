using System.IO.Compression;
using System.Text;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// ClamAV unpacks content only up to its limits. The container has the limits of the default deployment.
// Every file here is accepted as an upload, so only the scan can stop it.
[Collection(ClamAvContainerCollection.Name)]
public sealed class IncompleteScanTests(ClamAvContainerFixture fixture)
{
    private const int MiB = 1024 * 1024;

    // Above the former limit of 100 MiB for one unpacked file, from which content was cut without a report.
    [Theory]
    [InlineData("docx", 99)]
    [InlineData("docx", 101)]
    [InlineData("docx", 390)]
    [InlineData("pdf", 101)]
    [InlineData("png", 101)]
    [InlineData("jpeg", 101)]
    public async Task Scan_DetectableContentBehindFiller_IsInfected(string format, int fillerMiB)
    {
        ClamAvScanResult result = await ScanAsync(format, fillerMiB, CreateZip(("test.com", AssembleEicarBytes())));

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
        Assert.Contains("Eicar", result.DetectionName, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("pdf")]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task Scan_ContentAboveTheScanLimit_IsNeverClean(string format)
    {
        AssertNotCompleted(await ScanAsync(format, 401, CreateZip(("test.com", AssembleEicarBytes()))));
        AssertNotCompleted(await ScanAsync(format, 401, []));
    }

    [Fact]
    public async Task Scan_ArchivesNestedTooDeeply_IsNeverClean()
    {
        byte[] archive = CreateZip(("test.com", AssembleEicarBytes()));
        for (int depth = 0; depth < 20; depth++)
        {
            archive = CreateZip(("inner.zip", archive));
        }

        AssertNotCompleted(await ScanAsync("docx", 0, archive));
    }

    [Fact]
    public async Task Scan_TooManyFilesInAnArchive_IsNeverClean()
    {
        // Files of a few bytes are counted, but hardly need time.
        (string, byte[])[] files = Enumerable.Range(0, 10_100)
            .Select(number => ($"{number}", Encoding.ASCII.GetBytes($"{number}")))
            .Append(("test.com", AssembleEicarBytes()))
            .ToArray();

        AssertNotCompleted(await ScanAsync("docx", 0, CreateZip(files)));
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("pdf")]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task Scan_LargeHarmlessContentWithinTheLimits_IsClean(string format)
    {
        ClamAvScanResult result = await ScanAsync(format, 150, []);

        Assert.True(result.Result == ScanAttemptResult.Clean, result.ToString());
    }

    private static void AssertNotCompleted(ClamAvScanResult result)
    {
        Assert.True(result.Result == ScanAttemptResult.Failed, result.ToString());
        Assert.Equal(ScanFailureCode.ScannerSizeLimit, result.FailureCode);
        Assert.False(result.IsRetryable);
    }

    // Puts the filler and then the content into one unpacked part of a valid file.
    private async Task<ClamAvScanResult> ScanAsync(string format, int fillerMiB, byte[] content)
    {
        using var file = new MemoryStream();
        switch (format)
        {
            case "docx":
                file.Write(TestFileContent.Docx());
                using (var archive = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
                {
                    WritePart(archive, "word/embeddings/part.bin", fillerMiB, content);
                }

                break;
            case "png":
            case "jpeg":
                file.Write(format == "png" ? TestFileContent.Png() : TestFileContent.Jpeg());
                using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    WritePart(archive, "part.bin", fillerMiB, content);
                }

                file.Write(format == "png" ? [] : [0xFF, 0xD9]);
                break;
            default:
                using (var compressed = new MemoryStream())
                {
                    using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                    {
                        WriteContent(zlib, fillerMiB, content);
                    }

                    file.Write(Encoding.ASCII.GetBytes(
                        "%PDF-1.4\n1 0 obj\n<</Type/Catalog>>\nendobj\n2 0 obj\n"
                        + $"<</Type/EmbeddedFile/Filter/FlateDecode/Length {compressed.Length}>>stream\n"));
                    file.Write(compressed.ToArray());
                    file.Write("\nendstream\nendobj\ntrailer\n<</Root 1 0 R>>\n%%EOF\n"u8);
                }

                break;
        }

        await AssertIsAcceptedAsUploadAsync(file.ToArray());
        file.Position = 0;
        var client = new ClamAvClient(Options.Create(new ClamAvOptions
        {
            Host = fixture.Host,
            Port = fixture.Port,
            TimeoutSeconds = 30,
            ScanTimeoutSeconds = 120
        }));
        return await client.ScanAsync(file, default);
    }

    private static async Task AssertIsAcceptedAsUploadAsync(byte[] content)
    {
        Assert.InRange(content.Length, 1, FileIngestionService.MaximumFileSizeBytes);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, content);
            await using FileStream stream = File.OpenRead(path);
            Assert.True((await new FileFormatValidator().ValidateAsync(stream, default)).IsStructurallyValid);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] CreateZip(params (string Name, byte[] Content)[] files)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in files)
            {
                using Stream stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(content);
            }
        }

        return output.ToArray();
    }

    private static void WritePart(ZipArchive archive, string name, int fillerMiB, byte[] content)
    {
        using Stream stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
        WriteContent(stream, fillerMiB, content);
    }

    private static void WriteContent(Stream stream, int fillerMiB, byte[] content)
    {
        byte[] filler = new byte[MiB];
        for (int index = 0; index < filler.Length; index++)
        {
            filler[index] = (byte)('a' + (index % 16));
        }

        for (int written = 0; written < fillerMiB; written++)
        {
            stream.Write(filler);
        }

        stream.Write(content);
    }

    // Never as one string, so that this file is not detected itself.
    private static byte[] AssembleEicarBytes() => Encoding.ASCII.GetBytes(string.Concat(
        "X5O!P%@AP[4\\PZX54(P^)7CC)7}$",
        "EICAR-STANDARD-ANTIVIRUS-TEST-FILE",
        "!$H+H*"));
}
