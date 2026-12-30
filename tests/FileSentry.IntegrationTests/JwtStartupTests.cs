using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// The limits of the settings for user logins. They are the same as in v1.2.4.
[Collection(AuthenticationApiCollection.Name)]
public sealed class JwtStartupTests(AuthenticationApiFactory factory)
{
    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("60", true)]
    [InlineData("61", false)]
    public void AccessTokenLifetime_IsFrom1To60Minutes(string minutes, bool starts) =>
        AssertStarts("AccessTokenLifetimeMinutes", minutes, starts);

    [Theory]
    [InlineData(31, false)]
    [InlineData(32, true)]
    public void SigningKey_HasAtLeast32Bytes(int bytes, bool starts) =>
        AssertStarts("SigningKey", new string('k', bytes), starts);

    private void AssertStarts(string setting, string value, bool starts)
    {
        using WebApplicationFactory<Program> changed = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection([new($"Jwt:{setting}", value)])));

        if (starts)
        {
            Assert.NotNull(changed.Services.GetRequiredService<IOptions<JwtOptions>>().Value);
        }
        else
        {
            OptionsValidationException exception = Assert.Throws<OptionsValidationException>(() => _ = changed.Services);
            Assert.Contains($"Jwt:{setting}", exception.Message, StringComparison.Ordinal);
        }
    }
}
