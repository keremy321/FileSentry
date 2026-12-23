using System.Net;
using FileSentry.Api.Infrastructure.Options;

namespace FileSentry.UnitTests;

public sealed class AuthenticationRateLimitOptionsTests
{
    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::")]
    [InlineData("fe80::1%2", "fe80::")]
    [InlineData("fe80::%3", "fe80::")]
    public void PartitionUsesIPv4OrIPv6Network(string? address, string expected)
    {
        Assert.Equal(expected, AuthenticationRateLimitOptions.PartitionKey(
            address is null ? null : IPAddress.Parse(address)));
    }
}
