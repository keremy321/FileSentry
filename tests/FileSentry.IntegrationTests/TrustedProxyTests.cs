using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class TrustedProxyTests(AuthenticationApiFactory factory)
{
    [Theory]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1")]
    [InlineData("192.0.2.0/24", "192.0.2.1")]
    [InlineData("2001:db8::/64", "2001:db8::1")]
    public async Task TrustedProxyUsesOnlyTheLastHop(string proxies, string peer)
    {
        using var api = Create(proxies);
        Assert.Equal(400, await LoginAsync(api, peer, "203.0.113.1, 192.0.2.1"));
        Assert.Equal(429, await LoginAsync(api, peer, "203.0.113.2, 192.0.2.1"));
        Assert.Equal(400, await LoginAsync(api, peer, "203.0.113.2, 198.51.100.1"));
        Assert.Equal(429, await LoginAsync(api, peer, "::ffff:198.51.100.1"));
        Assert.Equal(400, await LoginAsync(api, peer, "2001:db8:1::1"));
        Assert.Equal(429, await LoginAsync(api, peer, "2001:db8:1::2"));
        Assert.Equal(400, await LoginAsync(api, peer, "2001:db8:1:1::1"));
    }

    [Theory]
    [InlineData(null, "127.0.0.1")]
    [InlineData("", "::1")]
    [InlineData("192.0.2.1", "::1")]
    [InlineData("192.0.2.1", "127.0.0.2")]
    [InlineData("192.0.2.1", "192.0.2.2")]
    [InlineData("192.0.2.1", null)]
    public async Task UnknownOrUnconfiguredPeerCannotChangeAddressOrScheme(string? proxies, string? peer)
    {
        using var api = Create(proxies);
        Assert.Equal(400, await LoginAsync(api, peer, "203.0.113.1"));
        Assert.Equal(429, await LoginAsync(api, peer, "203.0.113.2"));
        Assert.Equal(307, await LoginAsync(api, peer, "203.0.113.3", "https"));
    }

    [Fact]
    public async Task RepeatedAddressHeadersAndOneSchemeUseTheFinalAddress()
    {
        using var api = Create("192.0.2.1");
        string[] fields = ["203.0.113.1", "198.51.100.1"];
        Assert.Equal(400, await LoginAsync(api, "192.0.2.1", fields, "https"));
        Assert.Equal(429, await LoginAsync(api, "192.0.2.1", "198.51.100.1", "https"));
        Assert.Equal(400, await LoginAsync(api, "192.0.2.1", "203.0.113.1", "https"));
    }

    [Fact]
    public async Task InvalidFinalAddressKeepsThePeerLimit()
    {
        using var api = Create("192.0.2.1");
        Assert.Equal(400, await LoginAsync(api, "192.0.2.1", StringValues.Empty));
        Assert.Equal(429, await LoginAsync(api, "192.0.2.1", "203.0.113.1, invalid"));
        Assert.Equal(429, await LoginAsync(api, "192.0.2.1", "203.0.113.1, "));
    }

    [Fact]
    public async Task TrustedSchemeAppliesBeforeRedirectionAndDoesNotChangeHostOrPath()
    {
        using var api = Create("192.0.2.1");
        Assert.Equal(400, await LoginAsync(api, "192.0.2.1", "203.0.113.1", "http, https"));
        Assert.Equal(307, await LoginAsync(api, "192.0.2.1", "203.0.113.2", "https, http"));
        Assert.Equal(307, await LoginAsync(api, "192.0.2.1", "203.0.113.3", "https, invalid"));
    }

    [Theory]
    [InlineData(null, "true", "ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("192.0.2.1", "True", "ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("0.0.0.0/0", null, "TrustedProxies")]
    public void InvalidSettingsStopStartup(string? proxies, string? enabled, string expected)
    {
        using var api = Create(proxies, enabled);
        var exception = Assert.Throws<InvalidOperationException>(() => _ = api.Services);
        Assert.Contains(expected, exception.Message);
    }

    private WebApplicationFactory<Program> Create(string? proxies, string? enabled = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TrustedProxies"] = proxies,
                ["ForwardedHeaders_Enabled"] = enabled,
                ["AuthenticationRateLimit:PermitLimit"] = "1",
                ["HTTPS_PORT"] = "443"
            })));

    private static async Task<int> LoginAsync(
        WebApplicationFactory<Program> api, string? peer, StringValues client, string? proto = null)
    {
        HttpContext result = await api.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
            HttpRequest request = context.Request;
            request.Method = "POST";
            request.Scheme = proto is null ? "https" : "http";
            request.Host = new HostString("localhost");
            request.Path = "/api/v1/auth/login";
            request.ContentType = "application/json";
            request.Headers["X-Forwarded-For"] = client;
            request.Headers["X-Forwarded-Proto"] = proto;
            request.Headers["X-Forwarded-Host"] = "other.example";
            request.Headers["X-Forwarded-Prefix"] = "/other";
        });

        if (result.Response.StatusCode == 307)
        {
            Assert.Equal("https://localhost/api/v1/auth/login", result.Response.Headers.Location.ToString());
        }

        return result.Response.StatusCode;
    }
}
