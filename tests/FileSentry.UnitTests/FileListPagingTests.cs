using System.Buffers.Text;
using FileSentry.Api.Application.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace FileSentry.UnitTests;

public sealed class FileListPagingTests
{
    private static readonly Guid FileId = Guid.Parse("de49c091-29a1-4f27-b6da-782bb3a62fa1");
    private static readonly FileListCursor Cursor = new(
        new DateTimeOffset(2026, 8, 14, 10, 0, 0, TimeSpan.Zero).AddMicroseconds(123_456),
        FileId);

    [Fact]
    public void Cursor_RoundTripsMicrosecondsAndId()
    {
        string encoded = Cursor.Encode();

        Assert.Equal(FileListCursor.EncodedLength, encoded.Length);
        Assert.All(encoded, character => Assert.True(
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_'));
        Assert.True(FileListCursor.TryDecode(encoded, out FileListCursor decoded));
        Assert.Equal(Cursor, decoded);
    }

    // Pinned so a format change cannot silently break cursors that clients still hold.
    [Fact]
    public void Cursor_FormatIsStable() =>
        Assert.Equal("AQDjGP3hXapA3knAkSmhTye22ngrs6YvoQ", Cursor.Encode());

    [Fact]
    public void Cursor_NormalizesOffsetAndDropsUnstoredTicks()
    {
        var other = new FileListCursor(
            Cursor.CreatedAtUtc.ToOffset(TimeSpan.FromHours(3)).AddTicks(9),
            FileId);

        Assert.Equal(Cursor.Encode(), other.Encode());
    }

    [Fact]
    public void Cursor_AcceptsTimestampRangeLimits()
    {
        foreach (DateTimeOffset createdAt in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue })
        {
            string encoded = new FileListCursor(createdAt, Guid.Empty).Encode();
            Assert.True(FileListCursor.TryDecode(encoded, out _));
        }
    }

    [Theory]
    [MemberData(nameof(InvalidCursors))]
    public void Cursor_RejectsAnythingEncodeDoesNotProduce(string value)
    {
        Assert.False(FileListCursor.TryDecode(value, out FileListCursor decoded));
        Assert.Equal(default, decoded);
    }

    public static TheoryData<string> InvalidCursors()
    {
        string valid = Cursor.Encode();
        return new TheoryData<string>
        {
            "",
            " ",
            FileId.ToString(),
            valid[..^1],
            valid + "A",
            valid + "==",
            " " + valid[1..],
            valid[..^1] + "\n",
            valid[..^1] + "=",
            valid[..^1] + "+",
            valid[..^1] + "/",
            valid[..^1] + "\0",
            valid[..^1] + "é",
            // The last character carries four unused bits that must be zero.
            valid[..^1] + "R",
            WithPayload(payload => payload[0] = 0),
            WithPayload(payload => payload[0] = 2),
            WithPayload(payload => payload[1] = 0x80),
            WithPayload(payload => payload[1] = 0x7f),
            new string('A', 100_000)
        };
    }

    [Fact]
    public void PageRequest_WithoutParameters_SelectsUnpagedList()
    {
        Assert.Null(FileListPageRequest.Parse(Query()));
        Assert.Null(FileListPageRequest.Parse(Query(("other", "1"))));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("50", 50)]
    [InlineData("100", 100)]
    public void PageRequest_LimitOnly_StartsAtFirstPage(string limit, int expected) =>
        Assert.Equal(
            new FileListPageRequest(expected, null),
            FileListPageRequest.Parse(Query(("limit", limit))));

    [Fact]
    public void PageRequest_CursorOnly_UsesDefaultLimit() =>
        Assert.Equal(
            new FileListPageRequest(FileListPageRequest.DefaultLimit, Cursor),
            FileListPageRequest.Parse(Query(("cursor", Cursor.Encode()))));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1\0")]
    [InlineData("1.0")]
    [InlineData("1e1")]
    [InlineData("0x10")]
    [InlineData("١")]
    [InlineData("101")]
    [InlineData("2147483648")]
    [InlineData("99999999999999999999999999")]
    [InlineData("ten")]
    public void PageRequest_InvalidLimit_IsRejected(string limit) =>
        AssertRejected("INVALID_LIMIT", Query(("limit", limit)));

    [Fact]
    public void PageRequest_RepeatedParameters_AreRejected()
    {
        string cursor = Cursor.Encode();

        AssertRejected("INVALID_LIMIT", Query(("limit", new StringValues(["10", "10"]))));
        AssertRejected("INVALID_CURSOR", Query(("cursor", new StringValues([cursor, cursor]))));
    }

    [Fact]
    public void PageRequest_InvalidCursor_IsRejectedWithoutReflectingIt()
    {
        FileAccessException exception = AssertRejected(
            "INVALID_CURSOR",
            Query(("limit", "10"), ("cursor", "attacker-text")));

        Assert.DoesNotContain("attacker-text", exception.Message, StringComparison.Ordinal);
        AssertRejected("INVALID_CURSOR", Query(("cursor", "")));
    }

    private static FileAccessException AssertRejected(string code, QueryCollection query)
    {
        FileAccessException exception = Assert.Throws<FileAccessException>(
            () => FileListPageRequest.Parse(query));
        Assert.Equal(StatusCodes.Status400BadRequest, exception.StatusCode);
        Assert.Equal(code, exception.Code);
        return exception;
    }

    private static QueryCollection Query(params (string Name, StringValues Value)[] values) =>
        new(values.ToDictionary(
            entry => entry.Name,
            entry => entry.Value,
            StringComparer.OrdinalIgnoreCase));

    private static string WithPayload(Action<byte[]> change)
    {
        byte[] payload = Base64Url.DecodeFromChars(Cursor.Encode());
        change(payload);
        return Base64Url.EncodeToString(payload);
    }
}
