using System.IO.Compression;
using System.Text;
using FileSentry.Api.Application.Files;

namespace FileSentry.UnitTests;

// ClamAV reads the header in front of each part, and .NET the list at the end. Every file here that is refused opens in
// .NET, or would hide something from one of the two.
public sealed class ZipStructureTests : IDisposable
{
    private const ushort HasDescriptor = 1 << 3;
    private const string Content = "The content of this part. The content of this part.";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"filesentry-zip-tests-{Guid.NewGuid():N}");

    public static TheoryData<string> Accepted => new(AcceptedFiles.Keys);

    public static TheoryData<string> Refused => new(RefusedFiles.Keys);

    // What common programs write.
    private static readonly Dictionary<string, Func<byte[]>> AcceptedFiles = new()
    {
        ["compressed"] = () => WriteWithDotNet(CompressionLevel.Optimal),
        ["stored"] = () => WriteWithDotNet(CompressionLevel.NoCompression),
        ["written in one pass"] = () => WriteWithDotNet(CompressionLevel.Optimal, canSeek: false),
        ["stored in one pass"] = () => WriteWithDotNet(CompressionLevel.NoCompression, canSeek: false),
        ["changed later"] = () => WriteWithDotNet(CompressionLevel.Optimal, isChanged: true),
        ["with a comment"] = () => WriteWithDotNet(CompressionLevel.Optimal, comment: "comment"),
        ["listed in another order"] = () => Build(file => file.Parts.Reverse()),
        ["empty part"] = () => Build(file => file.Parts[1] = new Part("empty", Method: 0, [], Content: "")),
        ["empty part without compressed data"] = () => Build(file => file.Parts[1] = new Part("empty", Method: 8, [], Content: "")),
        ["empty part with compressed data"] = () => Build(file => file.Parts[1] = new Part("empty", Method: 8, [3, 0], Content: "")),
        ["without parts"] = () => Build(file => file.Parts = []),
        ["descriptor without a signature"] = () => Build(file => file.Parts[1] =
            file.Parts[1] with { Flags = HasDescriptor, HeaderFlags = HasDescriptor, HeaderSizes = (0, 0), HeaderCrc = 0, Descriptor = 12 }),
        ["descriptor with large fields and without a signature"] = () => Build(file => file.Parts[1] =
            file.Parts[1] with { Flags = HasDescriptor, HeaderFlags = HasDescriptor, HeaderSizes = (0, 0), HeaderCrc = 0, Descriptor = 20 }),
        ["descriptor with large fields"] = () => Build(file => file.Parts[1] =
            file.Parts[1] with
            {
                Flags = HasDescriptor,
                HeaderFlags = HasDescriptor,
                HeaderSizes = (uint.MaxValue, uint.MaxValue),
                HeaderCrc = 0,
                Descriptor = 24,
                HeaderExtra = [1, 0, 16, 0, .. new byte[16]]
            })
    };

    private static readonly Dictionary<string, Func<byte[]>> RefusedFiles = new()
    {
        ["other method in the header"] = () => Change(part => part with { HeaderMethod = 14 }),
        ["other known method in the header"] = () => Change(part => part with { HeaderMethod = 0 }),
        ["other method"] = () => Change(part => part with { Method = 12, HeaderMethod = 12 }),
        ["encrypted in the header"] = () => Change(part => part with { HeaderFlags = 1 }),
        ["encrypted"] = () => Change(part => part with { Flags = 1, HeaderFlags = 1 }),
        ["hidden header values"] = () => Change(part => part with { Flags = 1 << 13, HeaderFlags = 1 << 13 }),
        ["other flags in the header"] = () => Change(part => part with { HeaderFlags = 1 << 11 }),
        ["no size in the header"] = () => Change(part => part with { HeaderSizes = (0, 0) }),
        ["smaller size in the header"] = () => Change(part => part with { HeaderSizes = (5, (uint)Content.Length) }),
        ["other unpacked size in the header"] = () => Change(part => part with { HeaderSizes = (part.PackedSize, 5) }),
        ["other checksum in the header"] = () => Change(part => part with { HeaderCrc = 5 }),
        ["larger fields in the header"] = () => Change(part => part with
        {
            HeaderSizes = (uint.MaxValue, uint.MaxValue),
            HeaderExtra = [1, 0, 16, 0, .. BitConverter.GetBytes((ulong)Content.Length), .. BitConverter.GetBytes((ulong)part.PackedSize)]
        }),
        ["larger fields in the list"] = () => Change(part => part with
        {
            ListedSizes = (uint.MaxValue, uint.MaxValue),
            ListedExtra = [1, 0, 16, 0, .. BitConverter.GetBytes((ulong)Content.Length), .. BitConverter.GetBytes((ulong)part.PackedSize)]
        }),
        ["other name in the header"] = () => Change(part => part with { HeaderName = "word/other.xml" }),
        ["other name of the same length in the header"] = () => Change(part => part with { HeaderName = "SECOND" }),
        // The rest of the name is in the next field, and the descriptor fits also without its first four bytes.
        ["shorter name in the header"] = () => Change(part => part with
        {
            Method = 0,
            HeaderMethod = 0,
            Data = Encoding.ASCII.GetBytes(Content),
            HeaderSizes = (0, 0),
            Flags = HasDescriptor,
            HeaderFlags = HasDescriptor,
            Descriptor = 16,
            HeaderName = "se",
            HeaderExtra = [.. "cond"u8]
        }),
        ["very long name"] = () => Change(part => part with { Name = new string('s', 1025), HeaderName = new string('s', 1025) }),
        ["no header"] = () => Change(part => part with { HeaderSignature = 5 }),
        ["no entry in the list"] = () => Change(part => part with { ListedSignature = 5 }),
        ["other packed size in the descriptor"] = () => ChangeDescriptor(16, part => (5, (uint)Content.Length)),
        ["other unpacked size in the descriptor"] = () => ChangeDescriptor(16, part => (part.PackedSize, 5)),
        ["other packed size in the descriptor with large fields"] = () => ChangeDescriptor(24, part => (5, (uint)Content.Length)),
        ["other unpacked size in the descriptor with large fields"] = () => ChangeDescriptor(24, part => (part.PackedSize, 5)),
        // Only the upper half of the field differs.
        ["much larger packed size in the descriptor"] = () =>
            ChangeDescriptor(24, part => (part.PackedSize + (1UL << 32), (uint)Content.Length)),
        ["much larger unpacked size in the descriptor"] = () =>
            ChangeDescriptor(24, part => (part.PackedSize, (uint)Content.Length + (1UL << 32))),
        ["data behind the descriptor"] = () => Change(part => part with
        {
            Flags = HasDescriptor,
            HeaderFlags = HasDescriptor,
            Descriptor = 20,
            DataBehind = [1]
        }),
        // The data says that it also contains the descriptor.
        ["data that ends in the next field"] = () => Change(_ =>
            new Part("second", Method: 8, [1, 67, 0, 188, 255, .. Encoding.ASCII.GetBytes(Content)], new string('x', 67))
            {
                Flags = HasDescriptor,
                HeaderFlags = HasDescriptor,
                Descriptor = 16
            }),
        ["other checksum in the descriptor"] = () => Change(part => part with
        {
            Flags = HasDescriptor,
            HeaderFlags = HasDescriptor,
            Descriptor = 16,
            DescriptorCrc = 5
        }),
        ["other signature of the descriptor"] = () => Change(part => part with
        {
            Flags = HasDescriptor,
            HeaderFlags = HasDescriptor,
            Descriptor = 16,
            DescriptorSignature = 5
        }),
        ["other sizes in the header with a descriptor"] = () => Change(part => part with
        {
            Flags = HasDescriptor,
            HeaderFlags = HasDescriptor,
            Descriptor = 16,
            HeaderSizes = (5, 5)
        }),
        ["no descriptor"] = () => Change(part => part with { Flags = HasDescriptor, HeaderFlags = HasDescriptor }),
        ["other content behind the listed size"] = () => Change(part => part with { ListedSizes = (part.PackedSize, 5), HeaderSizes = (part.PackedSize, 5) }),
        ["mistake behind the content"] = () => Change(_ => new Part("second", Method: 8, PackWithMistake(Content), Content)),
        ["no end behind the content"] = () => Change(_ => new Part("second", Method: 8, PackWithMistake(Content)[..^1], Content)),
        ["data behind the compressed content"] = () => Change(_ => new Part("second", Method: 8, [.. Pack(Content), .. Pack(Content)], Content)),
        ["much data behind the compressed content"] = () => Change(_ => new Part("second", Method: 8, [.. Pack(Content), .. new byte[100_000]], Content)),
        ["listed as empty"] = () => Change(_ => new Part("second", Method: 8, Pack(Content), Content: "")),
        ["listed as empty, but with a size"] = () => Change(_ => new Part("second", Method: 8, [], Content)),
        ["other size of a stored part"] = () => Change(part => part with
        {
            Method = 0,
            HeaderMethod = 0,
            Data = Encoding.ASCII.GetBytes(Content),
            HeaderSizes = ((uint)Content.Length, 5),
            ListedSizes = ((uint)Content.Length, 5)
        }),
        ["part that the list does not show"] = () => Change(part => part with { IsListed = false }),
        ["first part that the list does not show"] = () => Build(file => file.Parts[0] = file.Parts[0] with { IsListed = false }),
        ["data between two parts"] = () => Change(part => part with { DataBehind = [1] }),
        ["data in front of the list"] = () => Build(file => file.Parts[^1] = file.Parts[^1] with { DataBehind = [1] }),
        ["data behind the list"] = () => Build(file => file.DataBehindList = [1]),
        ["data behind the list, but within its size"] = () => Build(file =>
        {
            file.DataBehindList = [1];
            file.ListSizeDifference = 1;
        }),
        ["data behind the end"] = () => Build(file => file.DataBehindEnd = [1]),
        ["data listed twice"] = () => Build(file => file.IsLastListedTwice = true),
        ["part on another disk"] = () => Build(file => file.Disk = 1),
        ["end on another disk"] = () => Build(file => file.EndDisk = ushort.MaxValue),
        ["wrong number of parts"] = () => Build(file => file.CountDifference = file.DiskCountDifference = 1),
        ["other number of parts on this disk"] = () => Build(file => file.DiskCountDifference = 1),
        ["larger size of the list"] = () => Build(file => file.ListSizeDifference = 1),
        ["smaller size of the list"] = () => Build(file => file.ListSizeDifference = -1),
        ["mark of a second end in the last comment"] = () => Build(file =>
            file.Parts[^1] = file.Parts[^1] with { ListedComment = [.. "PK\x06\x07"u8, .. new byte[16]] }),
        ["second end"] = () => [.. Build(_ => { }), .. Build(_ => { })]
    };

    [Theory]
    [MemberData(nameof(Accepted))]
    public void IsConsistent_FileOfACommonProgram_IsAccepted(string file)
    {
        Assert.True(IsConsistent(AcceptedFiles[file]()));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void IsConsistent_FileThatCanBeReadInTwoWays_IsRefused(string file)
    {
        Assert.False(IsConsistent(RefusedFiles[file]()));
    }

    // Such a part must not be accepted.
    [Theory]
    [InlineData("other method in the header")]
    [InlineData("encrypted in the header")]
    [InlineData("no size in the header")]
    [InlineData("smaller size in the header")]
    public void ZipArchive_IgnoresTheHeader(string file)
    {
        using var archive = new ZipArchive(new MemoryStream(RefusedFiles[file]()));
        using Stream stream = archive.GetEntry("second")!.Open();
        byte[] content = new byte[Content.Length];
        stream.ReadExactly(content);

        Assert.Equal(Content, Encoding.ASCII.GetString(content));
    }

    // ClamAV ignores such a part completely.
    [Fact]
    public void ZipArchive_ShowsTheContentInFrontOfAMistake()
    {
        string content = Content + new string('x', 50_000);
        byte[] packed = PackWithMistake(content);
        byte[] file = Change(part => new Part("second", Method: 8, packed, content));
        using var archive = new ZipArchive(new MemoryStream(file));
        using Stream stream = archive.GetEntry("second")!.Open();
        byte[] start = new byte[Content.Length];
        stream.ReadExactly(start);

        Assert.Equal(Content, Encoding.ASCII.GetString(start));
        Assert.False(IsConsistent(file));
    }

    // The check sees the end of the compressed data only by what DeflateStream reads. The lengths are around the sizes of its
    // buffer and of ours. The test fails if a new version of .NET reads in another way.
    [Fact]
    public void IsConsistent_CompressedPart_IsAcceptedOnlyWithAnExactEnd()
    {
        var random = new Random(1);
        (int Length, CompressionLevel Level)[] cases =
        [
            .. Enumerable.Range(0, 200).Select(length => (length, CompressionLevel.Optimal)),
            .. Enumerable.Range(8180, 20).Select(length => (length, CompressionLevel.NoCompression)),
            .. Enumerable.Range(16_370, 20).Select(length => (length, CompressionLevel.NoCompression)),
            .. Enumerable.Range(65_530, 12).Select(length => (length, CompressionLevel.Optimal)),
            (1_000_000, CompressionLevel.NoCompression)
        ];

        foreach ((int length, CompressionLevel level) in cases)
        {
            byte[] content = new byte[length];
            random.NextBytes(content);
            byte[] packed = Pack(content, level);

            Assert.True(IsConsistent(CreateFile(packed, length)), $"{length} bytes");
            Assert.False(IsConsistent(CreateFile([.. packed, 0], length)), $"{length} bytes and one behind them");
            Assert.False(IsConsistent(CreateFile(packed[..^1], length)), $"{length} bytes without the end");
        }

        static byte[] CreateFile(byte[] packed, int length) =>
            Change(_ => new Part("second", Method: 8, packed, new string('x', length)));
    }

    // At every length, and with the size that .NET then shows.
    [Fact]
    public void IsConsistent_CutCompressedPart_IsRefused()
    {
        byte[] packed = Pack(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 200))), CompressionLevel.Optimal);
        for (int length = 1; length < packed.Length; length++)
        {
            using var content = new MemoryStream();
            using (var deflate = new DeflateStream(new MemoryStream(packed[..length]), CompressionMode.Decompress))
            {
                deflate.CopyTo(content);
            }

            Assert.False(IsConsistent(Change(_ =>
                new Part("second", Method: 8, packed[..length], new string('x', (int)content.Length)))));
        }
    }

    // A small file can be unpacked to very much. The two other parts have 51 bytes each, and the limit can also be reached
    // in a part without compression.
    [Theory]
    [InlineData(1, -103, true)]
    [InlineData(1, -102, false)]
    [InlineData(2, -103, true)]
    [InlineData(2, -102, false)]
    [InlineData(2, 5_000_000, false)]
    public void IsConsistent_MuchContent_IsAcceptedOnlyBelowTheLimit(int largePart, int difference, bool isAccepted)
    {
        int length = (400 * 1024 * 1024) + difference;
        byte[] packed = PackZeros(length);
        (uint, uint) sizes = ((uint)packed.Length, (uint)length);
        byte[] file = Build(zip =>
        {
            zip.Parts[largePart] = new Part(zip.Parts[largePart].Name, Method: 8, packed, "") { HeaderSizes = sizes, ListedSizes = sizes };
            int smallPart = 3 - largePart;
            zip.Parts[smallPart] = new Part(zip.Parts[smallPart].Name, Method: 0, Encoding.ASCII.GetBytes(Content), Content);
        });

        Assert.Equal(isAccepted, IsConsistent(file));
    }

    [Fact]
    public void IsConsistent_TooManyParts_IsRefused()
    {
        Assert.False(IsConsistent(Build(_ => { }), maximumPartCount: 2));
    }

    [Fact]
    public void IsConsistent_CancelledRequest_Ends()
    {
        Assert.Throws<OperationCanceledException>(() =>
            ZipStructure.IsConsistent(new MemoryStream(Build(_ => { })), 2048, new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(60)]
    public void IsConsistent_CutFile_IsRefused(int length)
    {
        Assert.False(IsConsistent(Build(_ => { })[..^length]));
        Assert.False(IsConsistent(Build(_ => { })[..length]));
    }

    public void Dispose() => File.Delete(_path);

    private bool IsConsistent(byte[] file, int maximumPartCount = 2048)
    {
        File.WriteAllBytes(_path, file);
        using FileStream stream = File.OpenRead(_path);
        try
        {
            return ZipStructure.IsConsistent(stream, maximumPartCount, default);
        }
        catch (InvalidDataException)
        {
            // The caller treats this as an invalid file.
            return false;
        }
    }

    private static byte[] WriteWithDotNet(
        CompressionLevel level,
        bool canSeek = true,
        bool isChanged = false,
        string comment = "")
    {
        using var file = new MemoryStream();
        using (var archive = new ZipArchive(canSeek ? file : new OnePassStream(file), ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.Comment = comment;
            foreach (string name in new[] { "first", "second" })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name, level).Open());
                writer.Write(Content);
            }
        }

        if (isChanged)
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true);
            archive.GetEntry("first")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("third").Open());
            writer.Write(Content);
        }

        return file.ToArray();
    }

    private static byte[] Change(Func<Part, Part> change) => Build(file => file.Parts[1] = change(file.Parts[1]));

    private static byte[] ChangeDescriptor(int length, Func<Part, (ulong PackedSize, ulong Size)> getSizes) => Change(part => part with
    {
        Flags = HasDescriptor,
        HeaderFlags = HasDescriptor,
        Descriptor = length,
        DescriptorSizes = getSizes(part)
    });

    // Writes three parts, by default as a correct file.
    private static byte[] Build(Action<ZipDescription> change)
    {
        var file = new ZipDescription
        {
            Parts = new[] { "first", "second", "third" }
                .Select(name => new Part(name, Method: 8, Pack(Content), Content))
                .ToArray()
        };
        change(file);

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        using var list = new MemoryStream();
        using var listWriter = new BinaryWriter(list);
        int count = 0;
        // The order of the list can differ from the order of the data.
        foreach (Part part in file.Parts.OrderBy(part => part.Name, StringComparer.Ordinal))
        {
            uint offset = (uint)output.Length;
            writer.Write(part.HeaderSignature);
            writer.Write((ushort)20);
            writer.Write(part.HeaderFlags);
            writer.Write(part.HeaderMethod);
            writer.Write(0u);
            writer.Write(part.HeaderCrc);
            writer.Write(part.HeaderSizes.PackedSize);
            writer.Write(part.HeaderSizes.Size);
            writer.Write((ushort)part.HeaderName.Length);
            writer.Write((ushort)part.HeaderExtra.Length);
            writer.Write(Encoding.ASCII.GetBytes(part.HeaderName));
            writer.Write(part.HeaderExtra);
            writer.Write(part.Data);
            if (part.Descriptor > 0)
            {
                if (part.Descriptor is 16 or 24)
                {
                    writer.Write(part.DescriptorSignature);
                }

                writer.Write(part.DescriptorCrc);
                (ulong packedSize, ulong size) = part.DescriptorSizes ?? (part.PackedSize, (uint)part.Content.Length);
                if (part.Descriptor < 20)
                {
                    writer.Write((uint)packedSize);
                    writer.Write((uint)size);
                }
                else
                {
                    writer.Write(packedSize);
                    writer.Write(size);
                }
            }

            writer.Write(part.DataBehind);
            if (!part.IsListed)
            {
                continue;
            }

            for (int copy = 0; copy < (file.IsLastListedTwice && part == file.Parts[^1] ? 2 : 1); copy++)
            {
                count++;
                (uint packedSize, uint size) = part.ListedSizes ?? (part.PackedSize, (uint)part.Content.Length);
                listWriter.Write(part.ListedSignature);
                listWriter.Write((ushort)20);
                listWriter.Write((ushort)20);
                listWriter.Write(part.Flags);
                listWriter.Write(part.Method);
                listWriter.Write(0u);
                listWriter.Write(part.Crc);
                listWriter.Write(packedSize);
                listWriter.Write(size);
                listWriter.Write((ushort)part.Name.Length);
                listWriter.Write((ushort)part.ListedExtra.Length);
                listWriter.Write((ushort)part.ListedComment.Length);
                listWriter.Write(file.Disk);
                listWriter.Write((ushort)0);
                listWriter.Write(0u);
                listWriter.Write(offset);
                listWriter.Write(Encoding.ASCII.GetBytes(part.Name));
                listWriter.Write(part.ListedExtra);
                listWriter.Write(part.ListedComment);
            }
        }

        uint listOffset = (uint)output.Length;
        writer.Write(list.ToArray());
        writer.Write(file.DataBehindList);
        writer.Write(0x06054B50u);
        writer.Write(file.EndDisk);
        writer.Write(file.EndDisk);
        writer.Write((ushort)(count + file.DiskCountDifference));
        writer.Write((ushort)(count + file.CountDifference));
        writer.Write((uint)(list.Length + file.ListSizeDifference));
        writer.Write(listOffset);
        writer.Write((ushort)0);
        writer.Write(file.DataBehindEnd);
        return output.ToArray();
    }

    private static byte[] Pack(string content) => Pack(Encoding.ASCII.GetBytes(content), CompressionLevel.Optimal);

    private static byte[] Pack(byte[] content, CompressionLevel level)
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, level, leaveOpen: true))
        {
            deflate.Write(content);
        }

        // .NET writes nothing at all for no content. Other programs write an empty block.
        return content.Length == 0 ? [3, 0] : packed.ToArray();
    }

    private static byte[] PackZeros(int length)
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] zeros = new byte[1024 * 1024];
            for (int rest = length; rest > 0; rest -= zeros.Length)
            {
                deflate.Write(zeros, 0, Math.Min(rest, zeros.Length));
            }
        }

        return packed.ToArray();
    }

    // The content in a block that is not the last one, and then a block of a type that does not exist.
    private static byte[] PackWithMistake(string content) =>
    [
        0,
        .. BitConverter.GetBytes((ushort)content.Length),
        .. BitConverter.GetBytes((ushort)~content.Length),
        .. Encoding.ASCII.GetBytes(content),
        0x07
    ];

    private sealed class ZipDescription
    {
        public required Part[] Parts { get; set; }

        public byte[] DataBehindList { get; set; } = [];

        public byte[] DataBehindEnd { get; set; } = [];

        public bool IsLastListedTwice { get; set; }

        public ushort Disk { get; set; }

        public ushort EndDisk { get; set; }

        public int CountDifference { get; set; }

        public int DiskCountDifference { get; set; }

        public int ListSizeDifference { get; set; }
    }

    // The checksum is any number, because neither program compares it with the content.
    private sealed record Part(string Name, ushort Method, byte[] Data, string Content)
    {
        public uint Crc => 0x12345678;

        public uint ListedSignature { get; init; } = 0x02014B50;

        public uint HeaderSignature { get; init; } = 0x04034B50;

        public uint DescriptorSignature { get; init; } = 0x08074B50;

        public uint DescriptorCrc { get; init; } = 0x12345678;

        public uint PackedSize => (uint)Data.Length;

        public ushort Flags { get; init; }

        public (uint PackedSize, uint Size)? ListedSizes { get; init; }

        public byte[] ListedExtra { get; init; } = [];

        public byte[] ListedComment { get; init; } = [];

        public bool IsListed { get; init; } = true;

        public string HeaderName { get; init; } = Name;

        public ushort HeaderFlags { get; init; }

        public ushort HeaderMethod { get; init; } = Method;

        public uint HeaderCrc { get; init; } = 0x12345678;

        public (uint PackedSize, uint Size) HeaderSizes { get; init; } = ((uint)Data.Length, (uint)Content.Length);

        public byte[] HeaderExtra { get; init; } = [];

        public int Descriptor { get; init; }

        public (ulong PackedSize, ulong Size)? DescriptorSizes { get; init; }

        public byte[] DataBehind { get; init; } = [];
    }

    // Like a network connection, so the sizes can only follow after the data.
    private sealed class OnePassStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
