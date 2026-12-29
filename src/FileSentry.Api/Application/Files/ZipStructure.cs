using System.Buffers.Binary;
using System.IO.Compression;

namespace FileSentry.Api.Application.Files;

// A ZIP file describes every part twice: in a header in front of its data, and in a list at the end. Not all programs use the
// same description, so if they differ, ClamAV can scan something else than what a user opens. So this accepts only files in
// which both agree on the name, flags, method, checksum, and sizes of every part, and in which every byte in front of the list
// belongs to a listed part. It does not compare extra fields, comments, times, versions, and attributes. It also does not check
// whether the checksum fits the content, because that does not change the bytes that a program reads.
internal static class ZipStructure
{
    // A file that reaches this limit is refused. ClamAV never scans that much, because its own limit is a little lower.
    private const long MaximumUnpackedBytes = 400L * 1024 * 1024;
    private const int MaximumNameLength = 1024;

    private const int EndRecordLength = 22;
    private const int ListedHeaderLength = 46;
    private const int LocalHeaderLength = 30;
    private const uint EndRecordSignature = 0x06054B50;
    private const uint ListedHeaderSignature = 0x02014B50;
    private const uint LocalHeaderSignature = 0x04034B50;
    private const uint DescriptorSignature = 0x08074B50;
    private const uint LargeEndLocatorSignature = 0x07064B50;
    private const int LargeEndLocatorLength = 20;

    private const ushort Stored = 0;
    private const ushort Deflated = 8;
    private const ushort HasDescriptor = 1 << 3;
    // The level of the compression, the descriptor, and names in UTF-8. Others mean encryption or something that nobody uses.
    private const ushort AllowedFlags = (1 << 1) | (1 << 2) | HasDescriptor | (1 << 11);

    // The format uses this value for "in a larger field", which not every program reads. In the list it never fits,
    // because no upload is that large. In a header it only means that the size follows after the data.
    private const uint InLargerField = uint.MaxValue;

    private sealed record Part(byte[] Name, ushort Flags, ushort Method, uint Crc, uint PackedSize, uint Size, uint Offset);

    public static bool IsConsistent(Stream stream, int maximumPartCount, CancellationToken cancellationToken)
    {
        try
        {
            if (ReadList(stream, maximumPartCount) is not (List<Part> parts, long listOffset))
            {
                return false;
            }

            parts.Sort((first, second) => first.Offset.CompareTo(second.Offset));
            long position = 0;
            long unpackedBytes = 0;
            byte[] buffer = new byte[64 * 1024];
            for (int index = 0; index < parts.Count; index++)
            {
                // Without a gap, so that no data is hidden between two parts.
                long next = index + 1 < parts.Count ? parts[index + 1].Offset : listOffset;
                if (parts[index].Offset != position
                    || FindData(stream, parts[index]) is not long dataOffset
                    || !HasExpectedEnd(stream, parts[index], dataOffset + parts[index].PackedSize, next)
                    || !HasExpectedContent(stream, parts[index], dataOffset, buffer, ref unpackedBytes, cancellationToken))
                {
                    return false;
                }

                position = next;
            }

            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    private static (List<Part> Parts, long Offset)? ReadList(Stream stream, int maximumPartCount)
    {
        // At the end of the file, followed only by its own comment.
        byte[] tail = Read(stream, Math.Max(0, stream.Length - EndRecordLength - ushort.MaxValue), null);
        int endIndex = tail.AsSpan(0, Math.Max(0, tail.Length - EndRecordLength + sizeof(uint))).LastIndexOf("PK\x05\x06"u8);
        if (endIndex < 0)
        {
            return null;
        }

        ReadOnlySpan<byte> end = tail.AsSpan(endIndex);
        int count = UInt16(end, 10);
        uint offset = UInt32(end, 16);
        long endOffset = stream.Length - tail.Length + endIndex;
        // With another number of the disk, .NET searches for a second list. Other programs find the list by its size.
        if (UInt32(end, 4) != 0
            || count > maximumPartCount
            || UInt16(end, 8) != count
            || UInt32(end, 12) != endOffset - offset
            || end.Length != EndRecordLength + UInt16(end, 20))
        {
            return null;
        }

        // Some programs always look for this signature here, and then use another list.
        if (endOffset >= LargeEndLocatorLength
            && UInt32(Read(stream, endOffset - LargeEndLocatorLength, sizeof(uint)), 0) == LargeEndLocatorSignature)
        {
            return null;
        }

        var parts = new List<Part>(count);
        long position = offset;
        for (int index = 0; index < count; index++)
        {
            byte[] header = Read(stream, position, ListedHeaderLength);
            int nameLength = UInt16(header, 28);
            if (UInt32(header, 0) != ListedHeaderSignature || nameLength > MaximumNameLength || UInt16(header, 34) != 0)
            {
                return null;
            }

            var part = new Part(
                Read(stream, position + ListedHeaderLength, nameLength),
                Flags: UInt16(header, 8),
                Method: UInt16(header, 10),
                Crc: UInt32(header, 16),
                PackedSize: UInt32(header, 20),
                Size: UInt32(header, 24),
                Offset: UInt32(header, 42));
            if ((part.Flags & ~AllowedFlags) != 0 || part.Method is not (Stored or Deflated))
            {
                return null;
            }

            parts.Add(part);
            position += ListedHeaderLength + nameLength + UInt16(header, 30) + UInt16(header, 32);
        }

        return position == endOffset ? (parts, offset) : null;
    }

    private static long? FindData(Stream stream, Part part)
    {
        byte[] header = Read(stream, part.Offset, LocalHeaderLength);
        if (UInt32(header, 0) != LocalHeaderSignature
            || UInt16(header, 6) != part.Flags
            || UInt16(header, 8) != part.Method
            || UInt16(header, 26) != part.Name.Length
            || !Read(stream, part.Offset + LocalHeaderLength, part.Name.Length).AsSpan().SequenceEqual(part.Name))
        {
            return null;
        }

        // A program that writes the data only once does not know these values yet. They then follow after the data.
        bool isComplete = (part.Flags & HasDescriptor) == 0;
        return IsExpected(UInt32(header, 14), part.Crc)
            && IsExpected(UInt32(header, 18), part.PackedSize)
            && IsExpected(UInt32(header, 22), part.Size)
                ? part.Offset + LocalHeaderLength + part.Name.Length + UInt16(header, 28)
                : null;

        bool IsExpected(uint actual, uint expected) =>
            actual == expected || (!isComplete && actual is 0 or InLargerField);
    }

    private static bool HasExpectedEnd(Stream stream, Part part, long end, long next)
    {
        if ((part.Flags & HasDescriptor) == 0)
        {
            return end == next;
        }

        // The signature is optional, and the sizes have 4 or 8 bytes.
        long length = next - end;
        if (length is not (12 or 16 or 20 or 24))
        {
            return false;
        }

        ReadOnlySpan<byte> descriptor = Read(stream, end, (int)length);
        if (length is 16 or 24)
        {
            if (UInt32(descriptor, 0) != DescriptorSignature)
            {
                return false;
            }

            descriptor = descriptor[sizeof(uint)..];
        }

        return UInt32(descriptor, 0) == part.Crc
            && (descriptor.Length == 12
                ? UInt32(descriptor, 4) == part.PackedSize && UInt32(descriptor, 8) == part.Size
                : BinaryPrimitives.ReadUInt64LittleEndian(descriptor[4..]) == part.PackedSize
                    && BinaryPrimitives.ReadUInt64LittleEndian(descriptor[12..]) == part.Size);
    }

    // Every part must be readable, have the listed size, and end exactly where its data ends. Otherwise some programs could
    // read less of it than others.
    private static bool HasExpectedContent(
        Stream stream,
        Part part,
        long dataOffset,
        byte[] buffer,
        ref long unpackedBytes,
        CancellationToken cancellationToken)
    {
        if (part.Method == Stored)
        {
            unpackedBytes += part.Size;
            return part.PackedSize == part.Size && unpackedBytes < MaximumUnpackedBytes;
        }

        // Some programs write an empty part without any data, so it has no end either.
        if (part.PackedSize == 0)
        {
            return part.Size == 0;
        }

        stream.Position = dataOffset;
        using var packed = new LimitedStream(stream, part.PackedSize);
        using var content = new DeflateStream(packed, CompressionMode.Decompress);
        long size = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = content.Read(buffer);
            if (read == 0)
            {
                return size == part.Size && packed.EndedExactly;
            }

            size += read;
            unpackedBytes += read;
            if (unpackedBytes >= MaximumUnpackedBytes)
            {
                return false;
            }
        }
    }

    // Everything up to the end without a count.
    private static byte[] Read(Stream stream, long offset, int? count)
    {
        stream.Position = offset;
        byte[] content = new byte[count ?? (stream.Length - offset)];
        stream.ReadExactly(content);
        return content;
    }

    private static ushort UInt16(ReadOnlySpan<byte> content, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(content[offset..]);

    private static uint UInt32(ReadOnlySpan<byte> content, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(content[offset..]);

    // Only the data of one part, so that nothing behind it is read as a part of it. DeflateStream does not say whether the
    // data has a proper end, or whether bytes follow after it, but its requests show it. It asks for more only after it has
    // used everything, and never after the end. So without an end it asks again after the last byte, and with bytes behind the
    // end it never asks for the last byte, which it gets alone. If a later version of .NET reads ahead, normal files are
    // refused, and the tests fail.
    private sealed class LimitedStream(Stream inner, long remaining) : Stream
    {
        private long _remaining = remaining;
        private bool _isDataMissing;

        public bool EndedExactly => _remaining == 0 && !_isDataMissing;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, _remaining > 1 ? _remaining - 1 : _remaining);
            int read = inner.Read(buffer[..count]);
            _remaining -= read;
            _isDataMissing |= read == 0;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
