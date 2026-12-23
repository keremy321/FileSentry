using System.Net;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Configuration;

namespace FileSentry.UnitTests;

public sealed class TrustedProxyOptionsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyListTrustsNobody(string? value)
    {
        TrustedProxyOptions options = Create(value);
        Assert.False(options.IsTrusted(IPAddress.Loopback));
        Assert.False(options.IsTrusted(IPAddress.IPv6Loopback));
        Assert.False(options.IsTrusted(IPAddress.Parse("192.0.2.1")));
    }

    [Fact]
    public void OnlyConfiguredPeersMatch()
    {
        TrustedProxyOptions options = Create("192.0.2.1, 198.51.100.0/24, ::1, 2001:db8::/64");
        Assert.True(options.IsTrusted(IPAddress.Parse("::ffff:192.0.2.1")));
        Assert.True(options.IsTrusted(IPAddress.Parse("198.51.100.255")));
        Assert.True(options.IsTrusted(IPAddress.IPv6Loopback));
        Assert.True(options.IsTrusted(IPAddress.Parse("2001:db8::ff")));
        Assert.False(options.IsTrusted(null));
        Assert.False(options.IsTrusted(IPAddress.Loopback));
        Assert.False(options.IsTrusted(IPAddress.Parse("192.0.2.2")));
        Assert.False(options.IsTrusted(IPAddress.Parse("2001:db8:0:1::1")));
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("::ffff:0:0/96")]
    [InlineData("0.0.0.0/1,128.0.0.0/1")]
    [InlineData("10.0.0.0/23")]
    [InlineData("2001:db8::/63")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:192.0.2.1")]
    [InlineData("192.0.2.1/24")]
    [InlineData("2001:db8::1/64")]
    [InlineData("192.0.2.1/33")]
    [InlineData("192.0.2.1/")]
    [InlineData("192.0.2.1,192.0.2.1/32")]
    [InlineData("2001:db8::1,2001:0db8::1")]
    [InlineData("192.0.2.1,")]
    [InlineData(" ")]
    [InlineData("proxy.example.org")]
    [InlineData("127.1")]
    [InlineData("0177.0.0.1")]
    [InlineData("192.0.2.1:8080")]
    [InlineData("[::1]:443")]
    [InlineData("fe80::1%1")]
    public void InvalidEntryNamesTheSetting(string value)
    {
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => Create(value));
        Assert.Contains("TrustedProxies", error.Message);
    }

    private static TrustedProxyOptions Create(string? value) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TrustedProxies"] = value
        }).Build());
}
