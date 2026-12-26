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

    // ClamAV cuts the last file of this archive off without a report. After the first scan it also remembers the
    // archive as harmless, so the second upload of the same content is a case of its own.
    [Theory]
    [InlineData("docx")]
    [InlineData("png-direct")]
    public async Task Scan_CabinetAboveTheScanLimit_IsNeverClean(string format)
    {
        byte[] cabinet = CreateCabinet(("filler", 400, []), ("test.zip", 0, CreateZip(("test.com", AssembleEicarBytes()))));

        AssertNotCompleted(await ScanAsync(format, 0, cabinet));
        AssertNotCompleted(await ScanAsync(format, 0, cabinet));
    }

    // Nobody can see from outside whether ClamAV unpacked such an archive completely.
    [Theory]
    [InlineData("docx", "cab")]
    [InlineData("docx", "chm")]
    [InlineData("docx", "7z")]
    [InlineData("png-direct", "cab")]
    [InlineData("png-direct", "7z")]
    public async Task Scan_ArchiveThatClamAvCanCutWithoutAReport_IsNeverClean(string format, string archive)
    {
        byte[] content = archive switch
        {
            "cab" => CreateCabinet(("x.txt", 0, "harmless"u8.ToArray())),
            "chm" => ReadHarmlessChm(),
            _ => Convert.FromBase64String(HarmlessSevenZip)
        };

        AssertNotCompleted(await ScanAsync(format, 0, content));
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("png-direct")]
    public async Task Scan_DetectableContentInCabinet_IsInfected(string format)
    {
        byte[] cabinet = CreateCabinet(("test.zip", 0, CreateZip(("test.com", AssembleEicarBytes()))));

        ClamAvScanResult result = await ScanAsync(format, 0, cabinet);

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
    }

    // Above 40 MB, ClamAV does not look into a web page by default.
    [Theory]
    [InlineData(1)]
    [InlineData(41)]
    [InlineData(150)]
    public async Task Scan_DetectableContentInLargeWebPage_IsInfected(int fillerMiB)
    {
        string embedded = Convert.ToBase64String(CreateZip(("test.com", AssembleEicarBytes())));
        byte[] start = Encoding.ASCII.GetBytes(
            $"<html><body><a href=\"data:application/octet-stream;base64,{embedded}\">x</a>\n");
        byte[] page = new byte[start.Length + (fillerMiB * MiB)];
        page.AsSpan().Fill((byte)'\n');
        start.CopyTo(page, 0);

        ClamAvScanResult result = await ScanAsync("docx", 0, page);

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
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
            case "png-direct":
                file.Write(TestFileContent.Png());
                file.Write(content);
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

    // Every file is in a folder of its own, compressed in independent blocks of 32 KiB.
    private static byte[] CreateCabinet(params (string Name, int FillerMiB, byte[] Content)[] files)
    {
        using var folders = new MemoryStream();
        using var entries = new MemoryStream();
        using var data = new MemoryStream();
        int headerLength = 36 + (8 * files.Length);
        int entriesLength = files.Sum(file => 17 + file.Name.Length);

        for (int index = 0; index < files.Length; index++)
        {
            (string name, int fillerMiB, byte[] content) = files[index];
            using var plain = new MemoryStream();
            WriteContent(plain, fillerMiB, content);
            byte[][] blocks = plain.ToArray().Chunk(32 * 1024).ToArray();

            Write(folders, (uint)(headerLength + entriesLength + data.Length), (ushort)blocks.Length, (ushort)1);
            Write(entries, (uint)plain.Length, 0u, (ushort)index, (ushort)0, (ushort)0, (ushort)0x20);
            entries.Write(Encoding.ASCII.GetBytes(name + '\0'));
            foreach (byte[] block in blocks)
            {
                using var compressed = new MemoryStream();
                compressed.Write("CK"u8);
                using (var deflate = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(block);
                }

                Write(data, 0u, (ushort)compressed.Length, (ushort)block.Length);
                data.Write(compressed.ToArray());
            }
        }

        using var cabinet = new MemoryStream();
        cabinet.Write("MSCF"u8);
        Write(cabinet, 0u, (uint)(headerLength + entriesLength + data.Length), 0u, (uint)headerLength, 0u);
        cabinet.Write([3, 1]);
        Write(cabinet, (ushort)files.Length, (ushort)files.Length, (ushort)0, (ushort)1, (ushort)0);
        cabinet.Write(folders.ToArray());
        cabinet.Write(entries.ToArray());
        cabinet.Write(data.ToArray());
        return cabinet.ToArray();
    }

    private static void Write(Stream stream, params object[] values)
    {
        foreach (object value in values)
        {
            stream.Write(value is uint number ? BitConverter.GetBytes(number) : BitConverter.GetBytes((ushort)value));
        }
    }

    // Both contain one text file with the word "harmless". The second one is compressed, because it is mostly empty.
    private const string HarmlessSevenZip =
        "N3q8ryccAAQ1PSS/UQAAAAAAAAAUAAAAAAAAAOtcx0NoYXJtbGVzcwEARAEEBgABCQgABwsBAAEBAAwIAAgKAcN3V54AAAUBGQEAEQ0AeAAuAHQA"
        + "eAB0AAAAFAoBAKCHA5ttld0BFQYBACCAgIEAAAAXBggBCUkABwsBAAEhIQEYDEUAAA==";

    private const string HarmlessChm =
        "eNrzDAl2Y2ZgYEgAYkYGCOBkYWAQ+MtYs6r6guA8HoYFJ5WevRFE4ydA1UpA6QooHSIAoc9A6X9QQ69A+TDgGRIcAJIKAWIukABQngnqhv9AAF"
        + "MHYjNC3ZQ1iSlWT/GC4NyfEDeEQOVhIMDX3ecRP0IfCLDpV+iVVJQwMHAwjIJRMApGwSgYBaNgFIyCUTAKRsEoGAWjYMgDRoaMxKLcnNTiYgCz"
        + "00Ik";

    private static byte[] ReadHarmlessChm()
    {
        using var decompressed = new MemoryStream();
        using var zlib = new ZLibStream(new MemoryStream(Convert.FromBase64String(HarmlessChm)), CompressionMode.Decompress);
        zlib.CopyTo(decompressed);
        return decompressed.ToArray();
    }

    // Never as one string, so that this file is not detected itself.
    private static byte[] AssembleEicarBytes() => Encoding.ASCII.GetBytes(string.Concat(
        "X5O!P%@AP[4\\PZX54(P^)7CC)7}$",
        "EICAR-STANDARD-ANTIVIRUS-TEST-FILE",
        "!$H+H*"));
}
