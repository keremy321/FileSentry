using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class StorageQuotaTests
{
    private static readonly Guid OwnerA = Guid.Parse("8f0e4c47-3a3b-4f8c-9d55-0b6f2f1a9c01");
    private static readonly Guid OwnerB = Guid.Parse("1b7e6a2d-0c4f-4e7a-a3d1-5f9b8c7d6e02");

    [Fact]
    public void Defaults_AreValidAndAllowOneMaximumSizeUpload()
    {
        var options = new StorageQuotaOptions();

        ValidateOptionsResult result = Validate(options);

        Assert.True(result.Succeeded);
        Assert.Equal(StorageQuotaOptions.DefaultQuotaBytes, options.DefaultOwnerQuotaBytes);
        Assert.True(options.DefaultOwnerQuotaBytes >= FileIngestionService.MaximumFileSizeBytes);
        Assert.Empty(options.OwnerOverrides);
    }

    [Fact]
    public void DefaultQuota_EqualToMaximumFileSize_IsValid()
    {
        ValidateOptionsResult result = Validate(new StorageQuotaOptions
        {
            DefaultOwnerQuotaBytes = FileIngestionService.MaximumFileSizeBytes
        });

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(FileIngestionService.MaximumFileSizeBytes - 1)]
    public void DefaultQuota_BelowMaximumFileSize_FailsValidation(long quotaBytes)
    {
        ValidateOptionsResult result = Validate(new StorageQuotaOptions
        {
            DefaultOwnerQuotaBytes = quotaBytes
        });

        Assert.True(result.Failed);
        Assert.Contains(
            "StorageQuota:DefaultOwnerQuotaBytes",
            result.FailureMessage,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(FileIngestionService.MaximumFileSizeBytes)]
    [InlineData(long.MaxValue)]
    public void Override_PositiveValue_IsValid(long quotaBytes)
    {
        ValidateOptionsResult result = Validate(WithOverride(OwnerA.ToString(), quotaBytes));

        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Override_NonPositiveValue_FailsValidation(long quotaBytes)
    {
        ValidateOptionsResult result = Validate(WithOverride(OwnerA.ToString(), quotaBytes));

        Assert.True(result.Failed);
        Assert.Contains("must be greater than zero", result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("")]
    public void Override_InvalidOwnerKey_FailsValidation(string key)
    {
        ValidateOptionsResult result = Validate(WithOverride(key, 100));

        Assert.True(result.Failed);
        Assert.Contains("non-empty owner GUIDs", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Override_SameOwnerInDifferentGuidFormats_FailsValidation()
    {
        var options = new StorageQuotaOptions
        {
            OwnerOverrides = new Dictionary<string, long>
            {
                [OwnerA.ToString("D")] = 100,
                [OwnerA.ToString("N")] = 200
            }
        };

        ValidateOptionsResult result = Validate(options);

        Assert.True(result.Failed);
        Assert.Contains("more than once", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Binding_EnvironmentStyleConfiguration_ProducesValidOverrides()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StorageQuota:DefaultOwnerQuotaBytes"] = "20971520",
                [$"StorageQuota:OwnerOverrides:{OwnerA}"] = "4096",
                [$"StorageQuota:OwnerOverrides:{OwnerB.ToString().ToUpperInvariant()}"] = "8192"
            })
            .Build();
        var options = new StorageQuotaOptions();

        configuration.GetSection(StorageQuotaOptions.SectionName).Bind(options);
        var policy = new StorageQuotaPolicy(Options.Create(options));

        Assert.True(Validate(options).Succeeded);
        Assert.Equal(4096, policy.GetQuotaBytes(OwnerA));
        Assert.Equal(8192, policy.GetQuotaBytes(OwnerB));
        Assert.Equal(20971520, policy.GetQuotaBytes(Guid.NewGuid()));
    }

    [Fact]
    public void GetQuotaBytes_UsesOverrideOtherwiseDefault()
    {
        StorageQuotaOptions options = WithOverride(OwnerA.ToString("N"), 1234);
        options.DefaultOwnerQuotaBytes = 50L * 1024 * 1024;
        var policy = new StorageQuotaPolicy(Options.Create(options));

        Assert.Equal(1234, policy.GetQuotaBytes(OwnerA));
        Assert.Equal(50L * 1024 * 1024, policy.GetQuotaBytes(OwnerB));
    }

    [Theory]
    [InlineData(0, 100, 100, true)]
    [InlineData(40, 60, 100, true)]
    [InlineData(41, 60, 100, false)]
    [InlineData(100, 0, 100, true)]
    [InlineData(100, 1, 100, false)]
    [InlineData(150, 1, 100, false)]
    [InlineData(0, 101, 100, false)]
    [InlineData(-1, 1, 100, false)]
    [InlineData(0, -1, 100, false)]
    [InlineData(long.MaxValue - 1, 1, long.MaxValue, true)]
    [InlineData(long.MaxValue, 1, long.MaxValue, false)]
    [InlineData(1, long.MaxValue, long.MaxValue, false)]
    public void Allows_IsInclusiveAtBoundaryAndOverflowSafe(
        long chargedBytes,
        long additionalBytes,
        long quotaBytes,
        bool expected)
    {
        Assert.Equal(expected, StorageQuotaPolicy.Allows(chargedBytes, additionalBytes, quotaBytes));
    }

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(40, 100, 60)]
    [InlineData(100, 100, 0)]
    [InlineData(150, 100, 0)]
    [InlineData(long.MaxValue, 1, 0)]
    [InlineData(0, long.MaxValue, long.MaxValue)]
    public void GetAvailableBytes_IsNeverNegative(
        long chargedBytes,
        long quotaBytes,
        long expected)
    {
        Assert.Equal(expected, StorageQuotaPolicy.GetAvailableBytes(chargedBytes, quotaBytes));
    }

    [Fact]
    public void GetOwnerLockKey_IsDeterministicAndFormatIndependent()
    {
        long first = StorageQuotaPolicy.GetOwnerLockKey(OwnerA);
        long second = StorageQuotaPolicy.GetOwnerLockKey(Guid.Parse(OwnerA.ToString("N")));

        Assert.Equal(first, second);
        Assert.Equal(KnownOwnerALockKey, first);
    }

    [Fact]
    public void GetOwnerLockKey_DiffersAcrossOwners()
    {
        HashSet<long> keys = Enumerable.Range(0, 1000)
            .Select(_ => StorageQuotaPolicy.GetOwnerLockKey(Guid.NewGuid()))
            .ToHashSet();

        Assert.Equal(1000, keys.Count);
        Assert.NotEqual(
            StorageQuotaPolicy.GetOwnerLockKey(OwnerA),
            StorageQuotaPolicy.GetOwnerLockKey(OwnerB));
    }

    // Pinned so an accidental change to the derivation (which would let an old and a new
    // application instance enforce the same owner under different locks) fails loudly.
    private const long KnownOwnerALockKey = -4239830593688851966;

    private static StorageQuotaOptions WithOverride(string key, long quotaBytes) => new()
    {
        OwnerOverrides = new Dictionary<string, long> { [key] = quotaBytes }
    };

    private static ValidateOptionsResult Validate(StorageQuotaOptions options) =>
        new StorageQuotaOptionsValidator().Validate(Options.DefaultName, options);
}
