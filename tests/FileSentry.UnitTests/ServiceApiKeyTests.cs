using FileSentry.Api.Security;
using Microsoft.Extensions.Primitives;

namespace FileSentry.UnitTests;

public sealed class ServiceApiKeyTests
{
    private const string Key = "a-service-key-with-at-least-32-bytes";

    [Fact]
    public void ExactKey_IsValid() => Assert.True(ServiceApiKey.IsValid(Key, Key));

    [Theory]
    [InlineData("")]
    [InlineData("a-service-key-with-at-least-32-byte")]
    [InlineData("a-service-key-with-at-least-32-bytes ")]
    [InlineData("A-service-key-with-at-least-32-bytes")]
    [InlineData(Key + "," + Key)]
    public void OtherKey_IsRefused(string supplied) => Assert.False(ServiceApiKey.IsValid(supplied, Key));

    [Fact]
    public void MissingOrRepeatedHeader_IsRefused()
    {
        Assert.False(ServiceApiKey.IsValid(StringValues.Empty, Key));
        Assert.False(ServiceApiKey.IsValid(new StringValues([null]), Key));
        Assert.False(ServiceApiKey.IsValid(new StringValues([Key, Key]), Key));
    }

    // Otherwise a mode that forgets to check its settings would be open for everyone.
    [Theory]
    [InlineData(0, false)]
    [InlineData(31, false)]
    [InlineData(32, true)]
    public void ConfiguredKey_NeedsAtLeast32Bytes(int length, bool expected)
    {
        string key = new('k', length);

        Assert.Equal(expected, ServiceApiKey.IsValid(key, key));
    }

    [Fact]
    public void KeyOverTheLengthLimit_IsRefusedWithoutAComparison()
    {
        string longest = new('k', 512);
        string tooLong = new('k', 513);

        Assert.True(ServiceApiKey.IsValid(longest, longest));
        Assert.False(ServiceApiKey.IsValid(tooLong, tooLong));
    }
}
