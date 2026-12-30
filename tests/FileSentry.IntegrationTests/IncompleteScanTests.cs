using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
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
    private const string IgnoredType = "CL_TYPE_IGNORED";
    private const UnixFileModes Executable = UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute
        | UnixFileModes.GroupRead | UnixFileModes.GroupExecute | UnixFileModes.OtherRead | UnixFileModes.OtherExecute;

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
    [InlineData("pdf")]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task Scan_ContentAboveTheScanLimit_IsNeverClean(string format)
    {
        AssertNotCompleted(await ScanAsync(format, 401, CreateZip(("test.com", AssembleEicarBytes()))));
        AssertNotCompleted(await ScanAsync(format, 401, []));
    }

    // The API refuses such a DOCX. ClamAV reports it too, so this rule only refuses files that could not become clean anyway.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Scan_DocxAtTheLimitOfTheApi_WouldNotBeCleanEither(int parts)
    {
        const int limitMiB = 400;
        using var filler = new MemoryStream();
        WriteContent(filler, limitMiB / parts, []);
        byte[] content = filler.ToArray();
        (string, byte[], CompressionLevel)[] files = Enumerable.Range(0, parts)
            .Select(index => ($"word/media/{index}.bin", content, CompressionLevel.Optimal))
            .ToArray();
        byte[] refused = CreateDocx(files);
        // One byte less than the limit, together with the necessary parts of the document.
        files[0].Item2 = content[..^(int)(1 + CountUnpackedBytes(refused) - (limitMiB * (long)MiB))];
        byte[] accepted = CreateDocx(files);

        Assert.False(await IsAcceptedAsUploadAsync(refused));
        AssertNotCompleted(await SendAsync(refused));
        Assert.True(await IsAcceptedAsUploadAsync(accepted));

        static long CountUnpackedBytes(byte[] file)
        {
            using var archive = new ZipArchive(new MemoryStream(file));
            return archive.Entries.Sum(part => part.Length);
        }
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
    [InlineData("docx", "iso-taken-for-another-type")]
    [InlineData("docx", "iso-taken-for-a-web-page")]
    [InlineData("docx", "udf")]
    [InlineData("docx", "udf-in-a-web-page")]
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
            "iso-taken-for-another-type" => [0x1F, 0x8B, 0x08, .. Decompress(HarmlessIso).Skip(3)],
            "iso-taken-for-a-web-page" => [.. "<html>"u8, .. Decompress(HarmlessIso).Skip(6)],
            // Only the marks by which ClamAV recognizes this type. Their usual place is the first one.
            "udf" => [.. new byte[32768], .. "\0BEA01"u8, .. new byte[4096]],
            "udf-in-a-web-page" => [.. "<html><body>"u8, .. new byte[300], .. "\0BEA01"u8, .. new byte[4096]],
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

    // ClamAV has rules for types that it does not scan. The test reads them from the installed signatures, so it also
    // fails for a new one that the Compose file does not know yet. CI runs it every week.
    [Fact]
    public async Task Scan_ContentOfTypesThatClamAvIgnores_IsNeverClean()
    {
        string[][] rules = (await fixture.ReadTypeRulesAsync()).Official.Where(rule => rule[5] == IgnoredType).ToArray();
        Assert.NotEmpty(rules);
        byte[] detectable = CreateZip(("test.com", AssembleEicarBytes()));
        var wrong = new List<string>();

        foreach (string[] rule in rules)
        {
            // The first kind can be scanned as another type. The second kind can only be reported.
            if (rule is not (["0", "0", ..] or ["1", "0,128", ..]))
            {
                wrong.Add($"new kind of rule: {string.Join(':', rule)}");
                continue;
            }

            bool isScanned = rule[0] == "0";
            byte[] start = Convert.FromHexString(rule[2]);
            byte[][] contents = isScanned
                ? [[.. start, .. detectable]]
                : [[.. start, .. detectable], [.. new byte[128], .. start, .. detectable], [.. "ID3"u8, .. start, .. detectable]];
            string[] formats = isScanned ? ["docx", "pdf", "png", "jpeg"] : ["docx", "pdf", "png", "jpeg", "png-direct"];
            foreach ((string format, byte[] content) in formats.SelectMany(format => contents.Select(content => (format, content))))
            {
                ClamAvScanResult result = await ScanAsync(format, 0, content);
                if (result.Result != ScanAttemptResult.Infected
                    && (isScanned || result.FailureCode != ScanFailureCode.ScannerSizeLimit))
                {
                    wrong.Add($"{rule[3]} in {format}: {result}");
                }
            }
        }

        AssertNone(wrong);
    }

    // These begin like a database, but ClamAV must still look into them as what they are.
    [Fact]
    public async Task Scan_DetectableContentInOldTarThatBeginsLikeAnIgnoredType_IsInfected()
    {
        ClamAvScanResult result = await ScanAsync("docx", 0, CreateTar("SQLite format 3", TarEntryFormat.V7, AssembleEicarBytes()));

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
    }

    [Theory]
    [InlineData("ID3")]
    [InlineData("OggS")]
    [InlineData(".RMF")]
    public async Task Scan_DetectableWebPageInTextThatBeginsLikeAnIgnoredType_IsInfected(string start)
    {
        string embedded = Convert.ToBase64String(CreateZip(("test.com", AssembleEicarBytes())));
        string page = start + new string('\n', 2000)
            + $"<html><body><a href=\"data:application/octet-stream;base64,{embedded}\">x</a></body></html>\n";

        ClamAvScanResult result = await ScanAsync("docx", 0, Encoding.ASCII.GetBytes(page));

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
    }

    // Most types are recognized by the first bytes, but some by bytes further back, and ClamAV uses only one rule. So a file
    // of one type could be taken for another one and not be unpacked. The rules come from the installed signatures.
    [Fact]
    public async Task Scan_ContentThatMatchesTheRulesOfTwoTypes_IsNeverClean()
    {
        const int functionalityLevel = 217; // of ClamAV 1.4.7
        (string[][] official, string[][] own) = await fixture.ReadTypeRulesAsync();
        TypeRule[] ownRules = own.Select(CreateRule).ToArray();
        TypeRule[] rules = official
            .Where(rule => rule[0] == "0"
                && ReadLevel(rule, 6, 0) <= functionalityLevel
                && ReadLevel(rule, 7, int.MaxValue) >= functionalityLevel)
            .Select(CreateRule)
            .Concat(ownRules.Where(rule => rule.Offset == 0))
            .ToArray();
        TypeRule[] starts = rules.Where(rule => rule.Offset == 0).ToArray();
        TypeRule[] others = rules.Where(rule => rule.Offset > 0).ToArray();
        Assert.True(starts.Length > 100 && others.Length > 2, $"{starts.Length} and {others.Length} rules");
        var wrong = new List<string>();

        foreach (TypeRule start in starts)
        {
            foreach (TypeRule other in others)
            {
                byte[] content = new byte[1024];
                other.Magic.CopyTo(content, other.Offset);
                start.Magic.CopyTo(content, 0);
                if (!content.AsSpan(other.Offset).StartsWith(other.Magic))
                {
                    continue;
                }

                ClamAvScanResult result = await SendAsync(content);
                if (result.FailureCode != ScanFailureCode.ScannerSizeLimit)
                {
                    wrong.Add($"{start.Type} with {other.Type}: {result}");
                }
            }
        }

        // Our rules at other positions hide every type, so a signature must report their content.
        foreach (TypeRule rule in ownRules.Where(rule => rule.Offset > 0))
        {
            byte[] content = [.. new byte[rule.Offset], .. rule.Magic, .. new byte[500]];
            if (rule.Offset >= 5)
            {
                "%PDF-"u8.CopyTo(content);
            }

            ClamAvScanResult result = await SendAsync(content);
            if (result.FailureCode != ScanFailureCode.ScannerSizeLimit)
            {
                wrong.Add($"our rule at {rule.Offset}: {result}");
            }
        }

        // Our rules come last, so they must not be longer or shorter versions of an official one for another type.
        wrong.AddRange(
            from ownRule in ownRules
            from rule in starts.Except(ownRules)
            where rule.Type is not (IgnoredType or "CL_TYPE_TEXT_ASCII" or "CL_TYPE_BINARY_DATA")
            where ownRule.Offset == 0
                && (ownRule.Magic.AsSpan().StartsWith(rule.Magic) || rule.Magic.AsSpan().StartsWith(ownRule.Magic))
            select $"{Convert.ToHexString(ownRule.Magic)} hides {rule.Type}");

        AssertNone(wrong);

        static TypeRule CreateRule(string[] rule) =>
            new(int.Parse(rule[1], CultureInfo.InvariantCulture), Convert.FromHexString(rule[2]), rule[5]);

        static int ReadLevel(string[] rule, int index, int missing) =>
            rule.Length > index && rule[index].Length > 0 ? int.Parse(rule[index], CultureInfo.InvariantCulture) : missing;
    }

    private sealed record TypeRule(int Offset, byte[] Magic, string Type);

    // These starts are not in the rules above, because ClamAV recognizes them in another way.
    [Fact]
    public async Task Scan_ProgramOrWebPageThatLooksLikeATarFile_IsNeverClean()
    {
        foreach (byte[] start in new[] { [0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2], "a text <b>and a tag</b>"u8.ToArray() })
        {
            byte[] content = new byte[1024];
            start.CopyTo(content, 0);
            "ustar"u8.CopyTo(content.AsSpan(257));

            AssertNotCompleted(await SendAsync(content));
        }
    }

    // The same with valid uploads.
    [Fact]
    public async Task Scan_UploadThatLooksLikeAnotherType_IsNeverClean()
    {
        (int Offset, byte[] Magic)[] marks =
        [
            (4, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]),
            (257, "ustar"u8.ToArray()),
            (512, "EFI PART"u8.ToArray())
        ];
        byte[] detectable = CreateZip(("test.com", AssembleEicarBytes()));
        var wrong = new List<string>();

        foreach ((int offset, byte[] magic) in marks)
        {
            byte[] CreateFile(byte[] start, byte[] end) =>
                [.. start, .. new byte[offset - start.Length], .. magic, .. new byte[600], .. detectable, .. end];

            var files = new Dictionary<string, byte[]> { ["jpeg"] = CreateFile([0xFF, 0xD8, 0xFF, 0xE0], [0xFF, 0xD9]) };
            if (offset > 200)
            {
                const int headerLength = 31; // with a name of one character
                files["png"] = CreateFile(TestFileContent.Png(), []);
                files["pdf"] = CreateFile("%PDF-1.4\n%"u8.ToArray(), "\n%%EOF\n"u8.ToArray());
                files["docx"] = CreateDocx(
                    ("a", [.. new byte[offset - headerLength], .. magic, .. new byte[600]], CompressionLevel.NoCompression),
                    ("word/part.bin", detectable, CompressionLevel.Optimal));
            }

            foreach ((string format, byte[] file) in files)
            {
                Assert.True(file.AsSpan(offset).StartsWith(magic));
                ClamAvScanResult result = await ScanUploadAsync(file);
                if (result.Result == ScanAttemptResult.Clean)
                {
                    wrong.Add($"{format} with other bytes at {offset}");
                }
            }
        }

        AssertNone(wrong);
    }

    // A ZIP file inside an upload is not checked by the API. ClamAV reads the header in front of each part, and ignores the
    // part if it does not understand the header. Other programs use the list at the end of the file.
    [Fact]
    public async Task Scan_ZipWithAHeaderThatClamAvIgnores_IsNeverClean()
    {
        var changes = new Dictionary<string, Action<byte[]>>
        {
            ["unknown method"] = zip => zip[8] = 14,
            ["encrypted"] = zip => zip[6] |= 1,
            ["masked"] = zip => zip[7] |= 0x20,
            ["no size"] = zip => zip.AsSpan(18, 4).Clear(),
            ["size in another field"] = zip => zip.AsSpan(18, 8).Fill(0xFF),
            // ClamAV understands sizes behind the data only in a file that is a ZIP from the start.
            ["sizes behind the data"] = zip =>
            {
                zip[6] |= 8;
                zip.AsSpan(14, 12).Clear();
            }
        };
        byte[] eicar = AssembleEicarBytes();
        var wrong = new List<string>();

        foreach ((string change, Action<byte[]> apply) in changes)
        {
            byte[] archive = CreateZip(("test.com", eicar));
            apply(archive);
            using (var readable = new ZipArchive(new MemoryStream(archive)))
            using (Stream content = readable.Entries[0].Open())
            {
                byte[] actual = new byte[eicar.Length];
                content.ReadExactly(actual);
                Assert.Equal(eicar, actual);
            }

            foreach (string format in new[] { "docx", "png-direct", "jpeg-direct" })
            {
                if ((await ScanAsync(format, 0, archive)).Result == ScanAttemptResult.Clean)
                {
                    wrong.Add($"{change} in {format}");
                }
            }
        }

        AssertNone(wrong);
    }

    // Common content that is close to the signatures above.
    [Theory]
    [InlineData("tar")]
    [InlineData("zip")]
    [InlineData("zip written in one pass")]
    [InlineData("docx")]
    public async Task Scan_HarmlessArchive_IsClean(string kind)
    {
        (string, byte[])[] files = [("readme.txt", "harmless"u8.ToArray()), ("empty.txt", [])];
        byte[] archive = kind switch
        {
            "tar" => CreateTar("readme.txt", TarEntryFormat.Ustar, "harmless"u8.ToArray()),
            "zip" => CreateZip(files),
            "zip written in one pass" => CreateZipInOnePass(files),
            _ => TestFileContent.Docx()
        };

        ClamAvScanResult result = await ScanAsync("docx", 0, archive);

        Assert.True(result.Result == ScanAttemptResult.Clean, result.ToString());
    }

    // The first bytes of a ZIP file can be in any other content. Only a possible header counts.
    [Fact]
    public async Task Scan_TextWithTheFirstBytesOfAZipFile_IsClean()
    {
        byte[] text = [.. "A ZIP file starts with PK\x03\x04, and these bytes are followed by the version and the flags. "u8, .. new byte[100]];

        ClamAvScanResult result = await ScanAsync("docx", 0, text);

        Assert.True(result.Result == ScanAttemptResult.Clean, result.ToString());
    }

    // ClamAV ends the scan at this part, because it would need too much memory. With some settings it forgets the error.
    [Fact]
    public async Task Scan_ErrorInFrontOfDetectableContent_IsNeverClean()
    {
        byte[] part = new byte[11_000_000];
        part.AsSpan().Fill((byte)'{');
        "{\\rtf1{\\object\\objemb;"u8.CopyTo(part);

        ClamAvScanResult result = await ScanUploadAsync(CreateDocx(
            ("word/a.rtf", part, CompressionLevel.Optimal),
            ("word/b.zip", CreateZip(("test.com", AssembleEicarBytes())), CompressionLevel.Optimal)));

        AssertNone(result.Result == ScanAttemptResult.Clean ? ["error"] : []);
    }

    // Our file replaces what ClamAV sends for the same setting. It has no line for version 1.4 now. If one comes, it can
    // have a reason, so ours must be compared with it. CI runs this every week.
    [Fact]
    public async Task OfficialSettings_HaveNoLineThatOursReplaces()
    {
        string[][] settings = await fixture.ReadOfficialSettingsAsync();
        Assert.NotEmpty(settings);

        AssertNone(settings
            .Where(line => line[0] == "DOCUMENT"
                && int.Parse(line.ElementAtOrDefault(2) ?? "0", CultureInfo.InvariantCulture) <= 219
                && int.Parse(line.ElementAtOrDefault(3) ?? "999", CultureInfo.InvariantCulture) >= 210)
            .Select(line => string.Join(':', line))
            .ToArray());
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
        string[] command = ReadScanCommandOfTheUpgradeGuide();
        Assert.Equal("/scan", command[^1]);

        await using IContainer container = ClamAvContainerFixture.CreateContainer(withSignatures: true, command)
            .WithResourceMapping(CreateCabinet(("x.txt", 0, "harmless"u8.ToArray())), FilePath.Of("/scan/existing-file"))
            .WithResourceMapping(CreateZip(("test.com", AssembleEicarBytes())), FilePath.Of("/scan/malware"))
            .WithResourceMapping([.. "ID3"u8, .. CreateZip(("test.com", AssembleEicarBytes()))], FilePath.Of("/scan/ignored-type"))
            .WithResourceMapping([.. "%PDF-"u8, .. new byte[252], .. "ustar"u8, .. new byte[600]], FilePath.Of("/scan/two-types"))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await container.StartAsync(timeout.Token);

        Assert.Equal(1, await container.GetExitCodeAsync(timeout.Token));
        (string output, _) = await container.GetLogsAsync(ct: timeout.Token);
        Assert.Contains("/scan/existing-file: Heuristics.Limits.Exceeded.Cab", output, StringComparison.Ordinal);
        Assert.Matches("/scan/malware: .*Eicar.* FOUND", output);
        Assert.Matches("/scan/ignored-type: .*Eicar.* FOUND", output);
        Assert.Contains("/scan/two-types: Heuristics.Limits.Exceeded.TwoTypes", output, StringComparison.Ordinal);
        // The guide tells the reader to check this number.
        Assert.Matches(@"Known viruses: \d{7,}", output);
    }

    public static string[] ReadScanCommandOfTheUpgradeGuide()
    {
        return ClamAvContainerFixture.ReadRepositoryFile("docs", "upgrading.md")
            .Select(line => line.Trim())
            .SkipWhile(line => !line.StartsWith("clamscan ", StringComparison.Ordinal))
            .TakeWhile(line => line != "```")
            .SelectMany(line => line.TrimEnd('\\').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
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
        ContainerBuilder builder = ClamAvContainerFixture.CreateContainer(withSignatures: false)
            .WithResourceMapping(
                Encoding.ASCII.GetBytes($"#!/bin/sh\necho no download\nexit {(downloadFails ? 1 : 0)}\n"),
                FilePath.Of("/usr/bin/freshclam"),
                fileMode: Executable);
        if (existingFile is not null)
        {
            builder = builder.WithResourceMapping("x"u8.ToArray(), FilePath.Of($"/var/lib/clamav/{existingFile}"));
        }

        (long exitCode, string output, string errors) = await RunAsync(builder);

        Assert.Equal(1, exitCode);
        Assert.Contains("no download", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Starting ClamAV", output, StringComparison.Ordinal);
        Assert.Contains("ClamAV does not start, because its official signatures are missing.", errors, StringComparison.Ordinal);
    }

    // Without one of our files, ClamAV would skip content again without a report. The official signatures are only imitated,
    // and the command only shows that the start went on.
    [Theory]
    [InlineData(null)]
    [InlineData("filesentry.cdb")]
    [InlineData("filesentry.ldb")]
    [InlineData("filesentry.ftm")]
    [InlineData("filesentry.ndb")]
    [InlineData("filesentry.cfg")]
    public async Task ClamAvWithoutOneOfOurFiles_DoesNotStart(string? missingFile)
    {
        ContainerBuilder builder = ClamAvContainerFixture.CreateContainer(withSignatures: false, "echo", "the start went on")
            .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/main.cvd"))
            .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/daily.cvd"));
        if (missingFile is not null)
        {
            // A directory with this name, so the file cannot be written.
            builder = builder.WithResourceMapping("x"u8.ToArray(), FilePath.Of($"/var/lib/clamav/{missingFile}/x"));
        }

        (long exitCode, string output, string errors) = await RunAsync(builder);

        Assert.Equal(missingFile is null, exitCode == 0);
        Assert.Equal(missingFile is null, output.Contains("the start went on", StringComparison.Ordinal));
        Assert.Equal(missingFile is not null, errors.Contains($"{missingFile}: Is a directory", StringComparison.Ordinal));
    }

    // The positions in filesentry.ftm come from this command. The shell ignores its error in some places.
    [Fact]
    public async Task ClamAvWithoutAllPositionsInItsRules_DoesNotStart()
    {
        (long exitCode, string output, _) = await RunAsync(
            ClamAvContainerFixture.CreateContainer(withSignatures: false, "echo", "the start went on")
                .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/main.cvd"))
                .WithResourceMapping("x"u8.ToArray(), FilePath.Of("/var/lib/clamav/daily.cvd"))
                .WithResourceMapping("#!/bin/sh\necho 0\nexit 1\n"u8.ToArray(), FilePath.Of("/usr/local/bin/seq"), fileMode: Executable));

        Assert.NotEqual(0, exitCode);
        Assert.DoesNotContain("the start went on", output, StringComparison.Ordinal);
    }

    private static async Task<(long ExitCode, string Output, string Errors)> RunAsync(ContainerBuilder builder)
    {
        await using IContainer container = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await container.StartAsync(timeout.Token);
        long exitCode = await container.GetExitCodeAsync(timeout.Token);
        (string output, string errors) = await container.GetLogsAsync(ct: timeout.Token);
        return (exitCode, output, errors);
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

    // By default ClamAV searches a web page only in a simplified form, in which the archive is lost.
    [Theory]
    [InlineData("docx")]
    [InlineData("pdf")]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task Scan_DetectableContentBehindWebPage_IsInfected(string format)
    {
        byte[] page = Encoding.ASCII.GetBytes($"<html><body>{new string('x', 5000)}</body></html>\n");

        ClamAvScanResult result = await ScanAsync(format, 0, [.. page, .. CreateZip(("test.com", AssembleEicarBytes()))]);

        Assert.True(result.Result == ScanAttemptResult.Infected, result.ToString());
    }

    // The log of CI is public, so it must not describe a gap that is still open.
    private static void AssertNone(IReadOnlyCollection<string> wrong) => Assert.True(
        wrong.Count == 0,
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            ? string.Join('\n', wrong)
            : "The rules or settings of the Compose file may need an update, or a scan failed. Run this test locally for details.");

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
            case "jpeg-direct":
                file.Write(TestFileContent.Jpeg());
                file.Write(content);
                file.Write([0xFF, 0xD9]);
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
        Assert.True(await IsAcceptedAsUploadAsync(content));
        return await SendAsync(content);
    }

    private async Task<ClamAvScanResult> SendAsync(byte[] content)
    {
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

    private static async Task<bool> IsAcceptedAsUploadAsync(byte[] content)
    {
        Assert.InRange(content.Length, 1, FileIngestionService.MaximumFileSizeBytes);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, content);
            await using FileStream stream = File.OpenRead(path);
            return (await new FileFormatValidator().ValidateAsync(stream, default)).IsStructurallyValid;
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static byte[] CreateZip(params (string Name, byte[] Content)[] files)
    {
        using var output = new MemoryStream();
        WriteZip(output, CompressionLevel.NoCompression, files);
        return output.ToArray();
    }

    // Like a program that sends the file while it writes it. The sizes then follow after the data.
    private static byte[] CreateZipInOnePass(params (string Name, byte[] Content)[] files)
    {
        using var output = new MemoryStream();
        WriteZip(PipeWriter.Create(output, new StreamPipeWriterOptions(leaveOpen: true)).AsStream(), CompressionLevel.Optimal, files);
        return output.ToArray();
    }

    private static void WriteZip(Stream output, CompressionLevel level, (string Name, byte[] Content)[] files)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in files)
        {
            using Stream stream = archive.CreateEntry(name, level).Open();
            stream.Write(content);
        }
    }

    // The files come first, the necessary parts of a document after them.
    private static byte[] CreateDocx(params (string Name, byte[] Content, CompressionLevel Level)[] files)
    {
        using var output = new MemoryStream();
        using (var document = new ZipArchive(new MemoryStream(TestFileContent.Docx())))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content, CompressionLevel level) in files)
            {
                using Stream stream = archive.CreateEntry(name, level).Open();
                stream.Write(content);
            }

            foreach (ZipArchiveEntry part in document.Entries)
            {
                using Stream source = part.Open();
                using Stream target = archive.CreateEntry(part.FullName).Open();
                source.CopyTo(target);
            }
        }

        return output.ToArray();
    }

    private static byte[] CreateTar(string name, TarEntryFormat format, byte[] content)
    {
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, format, leaveOpen: true))
        {
            TarEntry entry = format == TarEntryFormat.V7
                ? new V7TarEntry(TarEntryType.V7RegularFile, name)
                : new UstarTarEntry(TarEntryType.RegularFile, name);
            entry.DataStream = new MemoryStream(content);
            writer.WriteEntry(entry);
        }

        return archive.ToArray();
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
