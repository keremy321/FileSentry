using System.Globalization;
using FileSentry.Api.Infrastructure.Scanning;

namespace FileSentry.UnitTests;

public sealed class ClamAvSignaturesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2026", 28221, "2026-12-24T06:26:25")]
    [InlineData("ClamAV 1.5.0-rc/1/Thu Jan  1 00:00:00 2026", 1, "2026-01-01T00:00:00")]
    // A container in another time zone can print a date that is some hours ahead.
    [InlineData("ClamAV 1.4.7/28222/Sat Dec 26 02:00:00 2026", 28222, "2026-12-26T02:00:00")]
    public void ExpectedAnswer_IsRead_InAnyCulture(string answer, int version, string builtAt)
    {
        CultureInfo culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            Assert.Equal(
                new ClamAvSignatures(version, new DateTimeOffset(
                    DateTime.Parse(builtAt, CultureInfo.InvariantCulture), TimeSpan.Zero)),
                ClamAvSignatures.Parse(answer, Now));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ClamAV 1.4.7")]
    [InlineData("PONG")]
    [InlineData("ClamAV 1.4.7/28221")]
    [InlineData("ClamAV 1.4.7/28221/")]
    [InlineData("ClamAV 1.4.7//Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/0/Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/-1/Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/ 1/Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/28221x/Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/99999999999/Thu Dec 24 06:26:25 2026")]
    [InlineData("Other 1.4.7/28221/Thu Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2026/more")]
    [InlineData("ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2026 more")]
    [InlineData("ClamAV 1.4.7/28221/Fri Dec 24 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/28221/Tue Feb 30 06:26:25 2026")]
    [InlineData("ClamAV 1.4.7/28221/2026-12-24T06:26:25")]
    [InlineData("ClamAV 1.4.7/28221/Sat Dec 26 02:00:01 2026")]
    [InlineData("ClamAV 1.4.7/28221/Thu Dec 24 06:26:25 2099")]
    public void AnyOtherAnswer_IsUnknown(string? answer) => Assert.Null(ClamAvSignatures.Parse(answer, Now));

    [Fact]
    public void DateAhead_HasNoNegativeAge()
    {
        var signatures = new ClamAvSignatures(1, Now.AddHours(3));

        Assert.Equal(TimeSpan.Zero, signatures.GetAge(Now));
        Assert.Equal(TimeSpan.FromHours(1), signatures.GetAge(Now.AddHours(4)));
    }
}
