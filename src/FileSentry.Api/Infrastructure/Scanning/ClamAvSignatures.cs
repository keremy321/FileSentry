using System.Globalization;

namespace FileSentry.Api.Infrastructure.Scanning;

// The daily signatures that ClamAV has loaded: their version number and when they were made.
public sealed record ClamAvSignatures(int Version, DateTimeOffset BuiltAtUtc)
{
    // ClamAV prints the date in the time zone of its container, which is at most 14 hours ahead of UTC.
    private static readonly TimeSpan MaximumTimeZoneOffset = TimeSpan.FromHours(14);

    // ctime of C fills the day of the month with a space.
    private static readonly string[] DateFormats = ["ddd MMM dd HH:mm:ss yyyy", "ddd MMM  d HH:mm:ss yyyy"];

    public TimeSpan GetAge(DateTimeOffset now) => now > BuiltAtUtc ? now - BuiltAtUtc : TimeSpan.Zero;

    // Reads an answer such as "ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2026". Null for everything else,
    // also for "ClamAV 1.4.7", which ClamAV answers without daily signatures, and for a date in the
    // future, which is as useless as none.
    public static ClamAvSignatures? Parse(string? answer, DateTimeOffset now)
    {
        string[] parts = answer?.Split('/') ?? [];
        return parts.Length == 3
            && parts[0].StartsWith("ClamAV ", StringComparison.Ordinal)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int version)
            && version > 0
            && DateTimeOffset.TryParseExact(
                parts[2],
                DateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset builtAtUtc)
            && builtAtUtc - now <= MaximumTimeZoneOffset
                ? new ClamAvSignatures(version, builtAtUtc)
                : null;
    }
}
