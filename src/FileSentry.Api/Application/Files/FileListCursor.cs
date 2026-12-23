using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;

namespace FileSentry.Api.Application.Files;

// The position after the last file of a page, in the list order (creation time, then ID).
// A cursor is unauthenticated client input and grants nothing: it only narrows a query that is
// already restricted to the authenticated owner, and it is never used to look up a file.
public readonly record struct FileListCursor(DateTimeOffset CreatedAtUtc, Guid FileId)
{
    public const int EncodedLength = 34;

    private const byte FormatVersion = 1;
    private const int PayloadLength = 1 + sizeof(long) + 16;
    private static readonly long MaximumMicroseconds =
        DateTimeOffset.MaxValue.UtcTicks / TimeSpan.TicksPerMicrosecond;

    // PostgreSQL stores microseconds, so a stored creation time is encoded without loss.
    public string Encode()
    {
        Span<byte> payload = stackalloc byte[PayloadLength];
        payload[0] = FormatVersion;
        BinaryPrimitives.WriteInt64BigEndian(
            payload[1..],
            CreatedAtUtc.UtcTicks / TimeSpan.TicksPerMicrosecond);
        FileId.TryWriteBytes(payload[(1 + sizeof(long))..], bigEndian: true, out _);
        return Base64Url.EncodeToString(payload);
    }

    // Accepts only the exact text that Encode produces.
    public static bool TryDecode(string value, out FileListCursor cursor)
    {
        cursor = default;
        if (value.Length != EncodedLength)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[PayloadLength];
        // Unlike TryDecodeFromChars, this overload reports invalid characters without throwing.
        if (Base64Url.DecodeFromChars(value, payload, out _, out int written) != OperationStatus.Done
            || written != PayloadLength
            || payload[0] != FormatVersion)
        {
            return false;
        }

        long microseconds = BinaryPrimitives.ReadInt64BigEndian(payload[1..]);
        if (microseconds < 0 || microseconds > MaximumMicroseconds)
        {
            return false;
        }

        var decoded = new FileListCursor(
            new DateTimeOffset(microseconds * TimeSpan.TicksPerMicrosecond, TimeSpan.Zero),
            new Guid(payload[(1 + sizeof(long))..], bigEndian: true));
        if (!string.Equals(decoded.Encode(), value, StringComparison.Ordinal))
        {
            return false;
        }

        cursor = decoded;
        return true;
    }
}
