using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class StartupValidationTests(AuthenticationApiFactory factory)
{
    [Fact]
    public void MissingPostgreSqlConnectionString_FailsStartupClearly()
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "ConnectionStrings:PostgreSql",
            " ");

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            "ConnectionStrings:PostgreSql",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short")]
    public void MissingOrWeakJwtSigningKey_FailsStartupClearly(string signingKey)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "Jwt:SigningKey",
            signingKey.Length == 0 ? " " : signingKey);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            "Jwt:SigningKey must contain at least 32 bytes.",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short")]
    public void MissingOrWeakServiceApiKey_FailsStartupClearly(string apiKey)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "ServiceAuthentication:ApiKey",
            apiKey.Length == 0 ? " " : apiKey);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            "ServiceAuthentication:ApiKey must contain at least 32 bytes",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ServiceAuthentication:ServiceId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("ServiceAuthentication:ServiceName", "invalid name")]
    public void InvalidServiceIdentity_FailsStartupClearly(string key, string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(key, value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains("ServiceAuthentication", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledServiceAuthentication_DoesNotRequireCredentialConfiguration()
    {
        using WebApplicationFactory<Program> disabledFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ServiceAuthentication:Enabled"] = "false",
                    ["ServiceAuthentication:ServiceId"] = null,
                    ["ServiceAuthentication:ServiceName"] = null,
                    ["ServiceAuthentication:ApiKey"] = null
                })));

        Assert.NotNull(disabledFactory.Services);
    }

    [Fact]
    public void InvalidScannerAttemptLimit_FailsStartupClearly()
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "ScannerWorker:MaximumAttempts",
            "0");

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            "ScannerWorker:MaximumAttempts",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("366")]
    public void InvalidSignatureWarningDays_FailsStartupClearly(string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "ClamAV:SignatureWarningDays", value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains("ClamAV:SignatureWarningDays", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UploadRateLimit:PermitLimit", "0")]
    [InlineData("UploadRateLimit:WindowSeconds", "0")]
    public void InvalidUploadRateLimit_FailsStartupClearly(string key, string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(key, value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains("UploadRateLimit", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("StorageQuota:DefaultOwnerQuotaBytes", "1024", "DefaultOwnerQuotaBytes")]
    [InlineData("StorageQuota:OwnerOverrides:not-a-guid", "1024", "OwnerOverrides")]
    [InlineData(
        "StorageQuota:OwnerOverrides:5d0c2a3e-7b4f-4f0e-9a51-3c2d1e0f9a8b",
        "0",
        "OwnerOverrides")]
    public void InvalidStorageQuota_FailsStartupClearly(
        string key,
        string value,
        string expectedSetting)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(key, value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            $"StorageQuota:{expectedSetting}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("StorageQuota:OwnerOverrides:5d0c2a3e-7b4f-4f0e-9a51-3c2d1e0f9a8b", "100MiB")]
    [InlineData("StorageQuota:OwnerOverrides:5d0c2a3e-7b4f-4f0e-9a51-3c2d1e0f9a8b", "")]
    [InlineData(
        "StorageQuota:OwnerOverrides:5d0c2a3e-7b4f-4f0e-9a51-3c2d1e0f9a8b",
        "9223372036854775808")]
    [InlineData("StorageQuota:DefaultOwnerQuotaBytes", "1GiB")]
    [InlineData("StorageQuota:DefaultOwnerQuota", "1073741824")]
    public void UnbindableStorageQuota_FailsStartupInsteadOfFallingBackToDefault(
        string key,
        string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(key, value);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => _ = invalidFactory.Services);

        Assert.True(
            exception.Message.Contains(key.Split(':')[^1], StringComparison.Ordinal)
                || exception.Message.Contains("ErrorOnUnknownConfiguration", StringComparison.Ordinal),
            exception.Message);
    }

    [Theory]
    [InlineData("MinimumFreeBytes", "0")]
    [InlineData("MinimumFreeBytes", "-1")]
    [InlineData("MinimumFreeBytes", "1024")]
    [InlineData("MaximumTotalBytes", "-1")]
    [InlineData("MaximumTotalBytes", "20971519")]
    public void InvalidStorageCapacity_FailsStartupClearly(string setting, string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            $"StorageCapacity:{setting}",
            value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            $"StorageCapacity:{setting}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MinimumFreeBytes", "1GiB")]
    [InlineData("MinimumFreeBytes", "")]
    [InlineData("MinimumFreeBytes", "9223372036854775808")]
    [InlineData("MaximumTotalBytes", "100MiB")]
    [InlineData("MaximumTotalBytes", "")]
    [InlineData("MinimumFree", "1073741824")]
    [InlineData("MaximumTotalByte", "1073741824")]
    public void UnbindableStorageCapacity_FailsStartupInsteadOfFallingBackToDefault(
        string setting,
        string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            $"StorageCapacity:{setting}",
            value);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => _ = invalidFactory.Services);

        Assert.True(
            exception.Message.Contains(setting, StringComparison.Ordinal)
                || exception.Message.Contains("ErrorOnUnknownConfiguration", StringComparison.Ordinal),
            exception.Message);
    }

    [Theory]
    [InlineData("MaximumConcurrentPerOwner", "0")]
    [InlineData("MaximumConcurrentPerOwner", "1001")]
    [InlineData("MaximumReceiveSeconds", "9")]
    [InlineData("MaximumReceiveSeconds", "3601")]
    public void InvalidUploadLimit_FailsStartupClearly(string setting, string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            $"UploadLimits:{setting}",
            value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains($"UploadLimits:{setting}", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MaximumConcurrentPerOwner", "")]
    [InlineData("MaximumReceiveSeconds", "5m")]
    [InlineData("MaximumConcurrentPerOwners", "5")]
    public void UnbindableUploadLimit_FailsStartupInsteadOfFallingBackToDefault(
        string setting,
        string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            $"UploadLimits:{setting}",
            value);

        Assert.Throws<InvalidOperationException>(() => _ = invalidFactory.Services);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("100001")]
    public void InvalidScanBacklogLimit_FailsStartupClearly(string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            "ScanBacklog:MaximumWaitingFiles",
            value);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains("ScanBacklog:MaximumWaitingFiles", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MaximumWaitingFiles", "1k")]
    [InlineData("MaximumWaitingFile", "1000")]
    public void UnbindableScanBacklogLimit_FailsStartupInsteadOfFallingBackToDefault(
        string setting,
        string value)
    {
        using WebApplicationFactory<Program> invalidFactory = WithConfiguration(
            $"ScanBacklog:{setting}",
            value);

        Assert.Throws<InvalidOperationException>(() => _ = invalidFactory.Services);
    }

    // Compose passes an unset variable on as an empty value.
    [Theory]
    [InlineData(null, ScanBacklogOptions.DefaultMaximumWaitingFiles)]
    [InlineData("", ScanBacklogOptions.DefaultMaximumWaitingFiles)]
    [InlineData("0", 0)]
    [InlineData("250", 250)]
    public void ScanBacklogLimit_IsOnByDefault_AlsoWithAnEmptyValue(string? value, int expected)
    {
        using WebApplicationFactory<Program> configuredFactory = WithConfiguration(
            "ScanBacklog:MaximumWaitingFiles",
            value);

        Assert.Equal(
            expected,
            configuredFactory.Services.GetRequiredService<IOptions<ScanBacklogOptions>>().Value.WaitingFileLimit);
    }

    [Fact]
    public void StuckJobTimeoutNotLongerThanScanTimeout_FailsStartupClearly()
    {
        using WebApplicationFactory<Program> invalidFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ClamAV:ScanTimeoutSeconds"] = "30",
                    ["ScannerWorker:StuckJobTimeoutSeconds"] = "30"
                })));

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => _ = invalidFactory.Services);

        Assert.Contains(
            "StuckJobTimeoutSeconds must exceed ClamAV:ScanTimeoutSeconds",
            exception.Message,
            StringComparison.Ordinal);
    }

    private WebApplicationFactory<Program> WithConfiguration(string key, string? value) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [key] = value
                })));
}
