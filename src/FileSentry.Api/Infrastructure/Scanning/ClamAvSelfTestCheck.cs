using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FileSentry.Api.Infrastructure.Scanning;

// One small and harmless content that ClamAV must answer in a known way. The limits for sizes are not here, because
// content that exceeds them needs seconds. IncompleteScanTests checks them with the delivered settings.
public sealed class ClamAvSelfTestCheck
{
    // Our own signatures use this name too, so that the API handles both in the same way.
    private const string LimitReport = "stream: Heuristics.Limits.Exceeded.";

    // ClamAV opens archives inside of archives up to a depth of 17.
    private const int HalfDepth = 10;

    private readonly Func<string, bool> _isExpected;

    private ClamAvSelfTestCheck(string name, string problem, byte[] content, Func<string, bool> isExpected)
    {
        Name = name;
        Problem = problem;
        Content = content;
        _isExpected = isExpected;
    }

    // In this order: the check of the cache needs ClamAV to know the content of the one before it.
    public static IReadOnlyList<ClamAvSelfTestCheck> All { get; } = CreateAll();

    public string Name { get; }

    // For the log.
    public string Problem { get; }

    public byte[] Content { get; }

    public bool IsExpected(string? answer) => answer is not null && _isExpected(answer);

    private static ClamAvSelfTestCheck[] CreateAll()
    {
        // In parts, so that no virus scanner reports this program.
        byte[] eicar = Encoding.ASCII.GetBytes(string.Concat(
            "X5O!P%@AP[4\\PZX54(P^)7CC)7}$", "EICAR-STANDARD-ANTIVIRUS-TEST-FILE", "!$H+H*"));
        byte[] chm = [.. "ITSF"u8, 3, 0, 0, 0];
        byte[] known = Nest("FileSentry self-test 1"u8.ToArray(), HalfDepth);
        return
        [
            new("malware", "it did not find the EICAR test text.", eicar, IsDetection),
            new(
                "pdf",
                "it did not find the EICAR test text in a compressed part of a PDF file. ScanPDF must be on.",
                CreatePdf(eicar),
                IsDetection),
            new(
                "limits",
                "it did not report content above its limits. AlertExceedsMax must be on, and MaxRecursion must have its default.",
                Nest("FileSentry self-test 2"u8.ToArray(), 2 * HalfDepth),
                IsLimitReport("Max")),
            new(
                "harmless",
                "it did not accept harmless content.",
                known,
                answer => string.Equals(answer, "stream: OK", StringComparison.Ordinal)),
            // Too deep as well, but its inner half was clean just now. A ClamAV that remembers this skips that half,
            // so it does not reach its limit and reports nothing.
            new(
                "cache",
                "it did not scan content again that it had seen before. DisableCache must be on.",
                Nest(known, HalfDepth),
                IsLimitReport("Max")),
            Signature("cab", "Cab", [.. "MSCF"u8, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0]),
            Signature("chm", "Chm", chm),
            Signature("7z", "SevenZip", [.. "7z"u8, 0xBC, 0xAF, 0x27, 0x1C, 0, 4]),
            Signature("egg", "Egg", [.. "EGGA"u8, 0, 1, 1, 2, 3, 4, 0, 0, 0, 0]),
            Signature("iso", "Iso", CreateIso()),
            // Each of these four needs one more of our files. Together with the checks above, the test notices every file
            // that is missing.
            new(
                "container",
                "it did not report a CAB file with an unusual header. filesentry.cdb is missing or has no effect.",
                CreateCabinet(),
                IsLimitReport("Cab")),
            new(
                "types",
                "it did not scan content of a type that it ignores by default. filesentry.ftm is missing or has no effect.",
                [.. "ID3"u8, .. chm],
                IsLimitReport("Chm")),
            new(
                "image",
                "it did not report an image that it cannot scan completely. filesentry.ndb is missing or has no effect.",
                [0x2F, 0x52, 0x47, 0x42, 0x0A, 0x49, 0x44, 0x0A, .. Enumerable.Repeat((byte)0xFF, 24)],
                IsLimitReport("Image")),
            new(
                "page",
                "it did not search the original text of a web page. filesentry.cfg is missing or has no effect. It needs ClamAV 1.4.",
                [.. "<html><body>"u8, .. chm],
                IsLimitReport("Chm"))
        ];
    }

    private static ClamAvSelfTestCheck Signature(string name, string signature, byte[] content) => new(
        name,
        "it did not report an archive that it can scan only in part. filesentry.ldb is missing or has no effect.",
        content,
        IsLimitReport(signature));

    private static bool IsDetection(string answer) =>
        answer.EndsWith(" FOUND", StringComparison.Ordinal)
        && !answer.StartsWith(LimitReport, StringComparison.Ordinal);

    // ClamAV adds ".UNOFFICIAL" to the names of our signatures.
    private static Func<string, bool> IsLimitReport(string name) => answer =>
        answer.StartsWith(LimitReport + name, StringComparison.Ordinal)
        && answer.EndsWith(" FOUND", StringComparison.Ordinal);

    private static byte[] Nest(byte[] content, int depth)
    {
        for (int level = 0; level < depth; level++)
        {
            using var file = new MemoryStream();
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry entry = archive.CreateEntry("a", CompressionLevel.NoCompression);
                // Always the same content, so that a cache of ClamAV that is still on knows it.
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using Stream stream = entry.Open();
                stream.Write(content);
            }

            content = file.ToArray();
        }

        return content;
    }

    private static byte[] CreatePdf(byte[] content)
    {
        using var file = new MemoryStream();
        using var stream = new MemoryStream();
        using (var compressed = new ZLibStream(stream, CompressionLevel.Optimal, leaveOpen: true))
        {
            compressed.Write(content);
        }

        file.Write("%PDF-1.4\n1 0 obj\n<</Type/Catalog>>\nendobj\n"u8);
        file.Write(Encoding.ASCII.GetBytes($"2 0 obj\n<</Filter/FlateDecode/Length {stream.Length}>>\nstream\n"));
        file.Write(stream.ToArray());
        file.Write("\nendstream\nendobj\ntrailer\n<</Root 1 0 R>>\n%%EOF\n"u8);
        return file.ToArray();
    }

    // With one small file. The second reserved field in the header is not zero, so filesentry.ldb does not report it.
    private static byte[] CreateCabinet()
    {
        byte[] cabinet = new byte[78];
        "MSCF"u8.CopyTo(cabinet);
        cabinet[8] = 78; // the size
        cabinet[12] = 1; // the reserved field
        cabinet[16] = 44; // the position of the entry of the file
        cabinet[24] = 3; // version 1.3, with one folder and one file
        cabinet[25] = 1;
        cabinet[26] = 1;
        cabinet[28] = 1;
        cabinet[36] = 62; // the position of the content, which is one block without compression
        cabinet[40] = 1;
        cabinet[44] = 8; // the size of the file
        cabinet[58] = 0x20; // its attributes and its name
        cabinet[60] = (byte)'a';
        cabinet[66] = 8; // the compressed and the original size of the block
        cabinet[68] = 8;
        "harmless"u8.CopyTo(cabinet.AsSpan(70));
        return cabinet;
    }

    // ClamAV recognizes an ISO file only by its complete structure: 16 empty sectors, a volume with the root directory
    // in sector 18, the end of the volumes, the directory with one file, and the file.
    private static byte[] CreateIso()
    {
        const int sector = 2048;
        byte[] iso = new byte[(19 * sector) + 8];
        Span<byte> volume = iso.AsSpan(16 * sector);
        "\u0001CD001\u0001"u8.CopyTo(volume);
        WriteBothOrders(volume[128..], sector, sizeof(ushort));
        WriteEntry(volume[156..], "\0"u8, 18, sector, flags: 2);
        Span<byte> end = iso.AsSpan(17 * sector);
        end[0] = 0xFF;
        "CD001\u0001"u8.CopyTo(end[1..]);
        Span<byte> directory = iso.AsSpan(18 * sector);
        WriteEntry(directory, "\0"u8, 18, sector, flags: 2);
        WriteEntry(directory[34..], "\u0001"u8, 18, sector, flags: 2);
        WriteEntry(directory[68..], "A;1"u8, 19, 8, flags: 0);
        "harmless"u8.CopyTo(iso.AsSpan(19 * sector));
        return iso;
    }

    private static void WriteEntry(Span<byte> target, ReadOnlySpan<byte> name, int sector, int size, byte flags)
    {
        target[0] = (byte)(33 + name.Length);
        WriteBothOrders(target[2..], sector, sizeof(uint));
        WriteBothOrders(target[10..], size, sizeof(uint));
        target[25] = flags;
        WriteBothOrders(target[28..], 1, sizeof(ushort));
        target[32] = (byte)name.Length;
        name.CopyTo(target[33..]);
    }

    // ISO 9660 stores each number twice.
    private static void WriteBothOrders(Span<byte> target, int value, int size)
    {
        if (size == sizeof(ushort))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)value);
            BinaryPrimitives.WriteUInt16BigEndian(target[size..], (ushort)value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)value);
            BinaryPrimitives.WriteUInt32BigEndian(target[size..], (uint)value);
        }
    }
}
