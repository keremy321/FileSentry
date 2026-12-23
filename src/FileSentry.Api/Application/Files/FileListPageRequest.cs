using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace FileSentry.Api.Application.Files;

public sealed record FileListPageRequest(int Limit, FileListCursor? Cursor)
{
    public const string LimitParameter = "limit";
    public const string CursorParameter = "cursor";
    public const string NextCursorHeader = "X-Next-Cursor";
    public const int DefaultLimit = 50;
    public const int MaximumLimit = 100;

    // Returns null when neither parameter is present, which selects the unpaged list. The raw
    // query is parsed because model binding hides empty and repeated values.
    public static FileListPageRequest? Parse(IQueryCollection query)
    {
        bool hasLimit = query.TryGetValue(LimitParameter, out StringValues limitValues);
        bool hasCursor = query.TryGetValue(CursorParameter, out StringValues cursorValues);
        if (!hasLimit && !hasCursor)
        {
            return null;
        }

        int limit = DefaultLimit;
        if (hasLimit && !TryParseLimit(limitValues, out limit))
        {
            throw new FileAccessException(
                StatusCodes.Status400BadRequest,
                "INVALID_LIMIT",
                "Invalid page limit",
                $"The limit must be a single whole number from 1 to {MaximumLimit}.");
        }

        if (!hasCursor)
        {
            return new FileListPageRequest(limit, null);
        }

        if (cursorValues.Count != 1
            || !FileListCursor.TryDecode(cursorValues[0] ?? string.Empty, out FileListCursor cursor))
        {
            throw new FileAccessException(
                StatusCodes.Status400BadRequest,
                "INVALID_CURSOR",
                "Invalid page cursor",
                $"The cursor must be a single value from the {NextCursorHeader} response header.");
        }

        return new FileListPageRequest(limit, cursor);
    }

    private static bool TryParseLimit(StringValues values, out int limit)
    {
        limit = 0;
        // The explicit digit check also rejects trailing NUL characters, which int.TryParse allows.
        return values.Count == 1
            && values[0] is { Length: > 0 } value
            && value.All(char.IsAsciiDigit)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
            && limit is >= 1 and <= MaximumLimit;
    }
}
