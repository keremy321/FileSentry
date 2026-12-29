using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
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

    // Two harmless blocks of random bytes that differ in six bits and have the same MD5. X. Wang and others published them in 2004.
    private static readonly byte[] FirstOfTheSameMd5 = Convert.FromBase64String(
        "0THdAsXm7sRpPZoGmK/5XC/KtYcSRn6rQARYPrj7f4lVrTQGCfSzAoPkiIMlcUFaCFEl6PfNyZ/ZHb3ygDc8W9iCPjFWNI9brm2s1DbJGcbdU+K0h9oD"
        + "/QI5YwbSSM2g6Z8zQg9XfujOVLZwgKgNHsaYIby2qIOTlvllK2/3KnA=");

    public static readonly byte[] SecondOfTheSameMd5 = FirstOfTheSameMd5
        .Select((value, index) => index is 19 or 45 or 59 or 83 or 109 or 123 ? (byte)(value ^ 0x80) : value)
        .ToArray();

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

    // ClamAV cuts the last file of this archive off without a report. With its cache, which the
    // Compose file turns off, it also remembers the archive as harmless, so the second upload of the same content is a case of its own.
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
    [InlineData("docx", "7z-encrypted-names")]
    [InlineData("docx", "egg")]
    [InlineData("docx", "iso")]
    [InlineData("png-direct", "cab")]
    [InlineData("png-direct", "cab-after-many-others")]
    [InlineData("png-direct", "7z")]
    [InlineData("png-direct", "7z-encrypted-names")]
    public async Task Scan_ArchiveThatClamAvCanCutWithoutAReport_IsNeverClean(string format, string archive)
    {
        byte[] content = archive switch
        {
            "cab" => CreateCabinet(("x.txt", 0, "harmless"u8.ToArray())),
            // ClamAV opens only a limited number of archives after an image. These have only their first bytes.
            "cab-after-many-others" => Enumerable.Repeat("Rar!\x1a\x07\0"u8.ToArray(), 11)
                .Append(CreateCabinet(("x.txt", 0, "harmless"u8.ToArray())))
                .SelectMany(bytes => bytes)
                .ToArray(),
            "chm" => Decompress(HarmlessChm),
            "iso" => Decompress(HarmlessIso),
            "egg" => [.. "EGGA"u8, 0, 1, 1, 2, 3, 4, 0, 0, 0, 0, 0x22, 0x82, 0xE2, 0x08],
            "7z-encrypted-names" => Convert.FromBase64String(HarmlessSevenZipWithEncryptedNames),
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

    // By default ClamAV does not scan content again if it has the MD5 of clean content.
    [Fact]
    public async Task Scan_ContentWithTheMd5OfCleanContent_IsScannedToo()
    {
        Assert.Equal(MD5.HashData(FirstOfTheSameMd5), MD5.HashData(SecondOfTheSameMd5));

        ClamAvScanResult first = await ScanAsync("docx", 0, FirstOfTheSameMd5);
        ClamAvScanResult second = await ScanAsync("docx", 0, SecondOfTheSameMd5);

        Assert.True(first.Result == ScanAttemptResult.Clean, first.ToString());
        Assert.True(second.Result == ScanAttemptResult.Infected, second.ToString());
        Assert.StartsWith(ClamAvContainerFixture.CollisionSignatureName, second.DetectionName, StringComparison.Ordinal);
    }

    // ClamAV does not always report content that fills this limit exactly, so nobody may know it.
    [Fact]
    public async Task MaximumScanSize_ChangesWithEveryStart_AndStaysBelowTheOtherLimits()
    {
        await using IContainer container = ClamAvContainerFixture
            .CreateContainer(withSignatures: true, "sed", "-n", "s/^MaxScanSize //p", "/etc/clamav/clamd.conf")
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);
        Assert.Equal(0, await container.GetExitCodeAsync(timeout.Token));
        // The same container again, like after "docker compose restart" or a crash.
        await container.StartAsync(timeout.Token);
        Assert.Equal(0, await container.GetExitCodeAsync(timeout.Token));

        (string output, _) = await container.GetLogsAsync(ct: timeout.Token);
        long[] sizes = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => long.Parse(line.Split(' ')[^1], CultureInfo.InvariantCulture)) // after the time
            .ToArray();
        Assert.Equal(2, sizes.Length);
        Assert.All(sizes, size => Assert.InRange(size, 399L * MiB, (400L * MiB) - 1));
        Assert.NotEqual(sizes[0], sizes[1]);
    }

    [Theory]
    [InlineData(60_000, true)]
    [InlineData(65_600, false)]
    public async Task Scan_PdfWithManyObjects_IsOnlyCleanWithinTheLimitOfClamAv(int objects, bool isWithinLimit)
    {
        byte[] pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj\n<</Type/Catalog>>\nendobj\n"
            + string.Concat(Enumerable.Range(2, objects - 1).Select(number => $"{number} 0 obj\n<<>>\nendobj\n"))
            + "trailer\n<</Root 1 0 R>>\n%%EOF\n");

        ClamAvScanResult result = await ScanUploadAsync(pdf);

        if (isWithinLimit)
        {
            Assert.True(result.Result == ScanAttemptResult.Clean, result.ToString());
        }
        else
        {
            AssertNotCompleted(result);
        }
    }

    // The upgrade guide has a command that scans the existing files once. It runs in the service of the Compose file,
    // so the start script must pass it on. Without a report nobody would notice that it did nothing.
    [Fact]
    public async Task ScanCommandOfTheUpgradeGuide_ReportsAnExistingFile()
    {
        string[] command = ClamAvContainerFixture.ReadRepositoryFile("docs", "upgrading.md")
            .Select(line => line.Trim())
            .SkipWhile(line => !line.StartsWith("clamscan ", StringComparison.Ordinal))
            .TakeWhile(line => line != "```")
            .SelectMany(line => line.TrimEnd('\\').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
        Assert.Equal("/scan", command[^1]);

        await using IContainer container = ClamAvContainerFixture.CreateContainer(withSignatures: true, command)
            .WithResourceMapping(CreateCabinet(("x.txt", 0, "harmless"u8.ToArray())), FilePath.Of("/scan/existing-file"))
            .WithResourceMapping(CreateZip(("test.com", AssembleEicarBytes())), FilePath.Of("/scan/malware"))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await container.StartAsync(timeout.Token);

        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        (string output, _) = await container.GetLogsAsync(ct: timeout.Token);
        Assert.Contains("/scan/existing-file: Heuristics.Limits.Exceeded.Cab", output, StringComparison.Ordinal);
        Assert.Matches("/scan/malware: .*Eicar.* FOUND", output);
        // The guide tells the reader to check this number.
        Assert.Matches(@"Known viruses: \d{7,}", output);
    }

    // Our own signatures are enough for ClamAV to start, and it would then call every file harmless. The download
    // ends without an error if the server limits it, so this freshclam does the same. A single file is not enough.
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("main.cvd", false)]
    [InlineData("daily.cld", false)]
    public async Task ClamAvWithoutItsOfficialSignatures_DoesNotStart(string? existingFile, bool downloadFails)
    {
        const UnixFileModes executable = UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute
            | UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute;
        ContainerBuilder builder = ClamAvContainerFixture.CreateContainer(withSignatures: false)
            .WithResourceMapping(
                Encoding.ASCII.GetBytes($"#!/bin/sh\necho no download\nexit {(downloadFails ? 1 : 0)}\n"),
                FilePath.Of("/usr/bin/freshclam"),
                fileMode: executable);
        if (existingFile is not null)
        {
            builder = builder.WithResourceMapping("x"u8.ToArray(), FilePath.Of($"/var/lib/clamav/{existingFile}"));
        }

        await using IContainer container = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);

        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        (string output, string errors) = await container.GetLogsAsync(ct: timeout.Token);
        Assert.Contains("no download", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Starting ClamAV", output, StringComparison.Ordinal);
        Assert.Contains("ClamAV does not start, because its official signatures are missing.", errors, StringComparison.Ordinal);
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

    internal static void AssertNotCompleted(ClamAvScanResult result)
    {
        Assert.True(result.Result == ScanAttemptResult.Failed, result.ToString());
        Assert.Equal(ScanFailureCode.ScannerSizeLimit, result.FailureCode);
        Assert.False(result.IsRetryable);
    }

    private Task<ClamAvScanResult> ScanAsync(string format, int fillerMiB, byte[] content) =>
        ScanUploadAsync(CreateUpload(format, fillerMiB, content));

    // Puts the filler and then the content into one unpacked part of a valid file.
    internal static byte[] CreateUpload(string format, int fillerMiB, byte[] content)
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

        return file.ToArray();
    }

    private async Task<ClamAvScanResult> ScanUploadAsync(byte[] content)
    {
        await AssertIsAcceptedAsUploadAsync(content);
        using var file = new MemoryStream(content);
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

    internal static byte[] CreateZip(params (string Name, byte[] Content)[] files)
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
    internal static byte[] CreateCabinet(params (string Name, int FillerMiB, byte[] Content)[] files)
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

    // All contain one text file with the word "harmless". The last two are compressed, because they are mostly empty.
    private const string HarmlessSevenZip =
        "N3q8ryccAAQ1PSS/UQAAAAAAAAAUAAAAAAAAAOtcx0NoYXJtbGVzcwEARAEEBgABCQgABwsBAAEBAAwIAAgKAcN3V54AAAUBGQEAEQ0AeAAuAHQA"
        + "eAB0AAAAFAoBAKCHA5ttld0BFQYBACCAgIEAAAAXBggBCUkABwsBAAEhIQEYDEUAAA==";

    private const string HarmlessSevenZipWithEncryptedNames =
        "N3q8ryccAATOZCfIgAAAAAAAAAAoAAAAAAAAAA1M4Q04yQXZmEXi6f5nz5IbUtRmHj9HTTMs34cH9GXdF61ZBW9siWrAQa6J++K1i1fRAsZKbi"
        + "lGF4r9hmFmT4v7KeykV34efG+g3Dpqgpj5egW6tuCzxTrp36KtcEQ/kGcJFHucRmPFFw/f5cslyRyOT3BDSanPDjzcVyQRvFtD+O6AhRcGEAEJ"
        + "cAAHCwEAASQG8QcBElMPvjp/VrH/Cj77GPN4YP0Q2AxlAAA=";

    private const string HarmlessIso =
        "eNrt2DEPwUAYBuCvBjoLZjGZRGcjo8QiYjVIDCz8/1CKREIrYhHPkza9XN/2kutw9zUCAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAE"
        + "jGk+EwS6JbYTGblt6/va/zcCkZNz/OZ6Tpy0wvmkWjGZfQPVm7Pw8AfOB4Xf8BgP9RXWNXJpJ+tIqe1vNEPd9i5KIf7aK/fU2kj/8DGsvBfDkf"
        + "Zb4KAAAAfLv+L6/d36n/zSIA/JbNar/brg8HMwEA/+ME6KwVKw==";

    private const string HarmlessChm =
        "eNrzDAl2Y2ZgYEgAYkYGCOBkYWAQ+MtYs6r6guA8HoYFJ5WevRFE4ydA1UpA6QooHSIAoc9A6X9QQ69A+TDgGRIcAJIKAWIukABQngnqhv9AAF"
        + "MHYjNC3ZQ1iSlWT/GC4NyfEDeEQOVhIMDX3ecRP0IfCLDpV+iVVJQwMHAwjIJRMApGwSgYBaNgFIyCUTAKRsEoGAWjYMgDRoaMxKLcnNTiYgCz"
        + "00Ik";

    private static byte[] Decompress(string content)
    {
        using var decompressed = new MemoryStream();
        using var zlib = new ZLibStream(new MemoryStream(Convert.FromBase64String(content)), CompressionMode.Decompress);
        zlib.CopyTo(decompressed);
        return decompressed.ToArray();
    }

    // Never as one string, so that this file is not detected itself.
    internal static byte[] AssembleEicarBytes() => Encoding.ASCII.GetBytes(string.Concat(
        "X5O!P%@AP[4\\PZX54(P^)7CC)7}$",
        "EICAR-STANDARD-ANTIVIRUS-TEST-FILE",
        "!$H+H*"));
}
