using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class StorageNamesTests : IDisposable
{
    private const string Identifier = "0f8fad5bd9cb469fa16570867728950e";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-names-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void TryParseStorageName_AcceptsCanonicalLowercaseName()
    {
        Assert.True(StoragePathProvider.TryParseStorageName($"{Identifier}.quarantine", out Guid fileId));
        Assert.Equal(Guid.ParseExact(Identifier, "N"), fileId);
    }

    [Theory]
    [InlineData("0F8FAD5BD9CB469FA16570867728950E.quarantine")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e.quarantine")]
    [InlineData("{0f8fad5b-d9cb-469f-a165-70867728950e}.quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e.tmp")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e.quarantine.quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e.quarantine ")]
    [InlineData(" 0f8fad5bd9cb469fa16570867728950e.quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950e.QUARANTINE")]
    [InlineData("../0f8fad5bd9cb469fa16570867728950.quarantine")]
    [InlineData("0f8fad5bd9cb469fa1657086772895/e.quarantine")]
    [InlineData("0f8fad5bd9cb469fa1657086772895\\e.quarantine")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData(".quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950g.quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950\u0661.quarantine")]
    [InlineData("0f8fad5bd9cb469fa16570867728950\uFF41.quarantine")]
    public void TryParseStorageName_RejectsNonCanonicalNames(string name)
    {
        Assert.False(StoragePathProvider.TryParseStorageName(name, out Guid fileId));
        Assert.Equal(Guid.Empty, fileId);
    }

    [Fact]
    public void TryParseStorageName_RejectsNull()
    {
        Assert.False(StoragePathProvider.TryParseStorageName(null, out _));
        Assert.False(StoragePathProvider.IsTempName(null));
    }

    [Fact]
    public void IsTempName_AcceptsOnlyCanonicalTempNames()
    {
        Assert.True(StoragePathProvider.IsTempName($"{Identifier}.tmp"));
        Assert.False(StoragePathProvider.IsTempName($"{Identifier}.quarantine"));
        Assert.False(StoragePathProvider.IsTempName($"{Identifier.ToUpperInvariant()}.tmp"));
        Assert.False(StoragePathProvider.IsTempName($"{Identifier}.tmp.tmp"));
        Assert.False(StoragePathProvider.IsTempName($"{Identifier}.TMP"));
        Assert.False(StoragePathProvider.IsTempName($"{Identifier}.tmp "));
        Assert.False(StoragePathProvider.IsTempName("0f8fad5b-d9cb-469f-a165-70867728950e.tmp"));
        Assert.False(StoragePathProvider.IsTempName(".tmp"));
    }

    [Fact]
    public void PromotionName_IsRecognizedOnlyInItsCanonicalForm()
    {
        string storageName = "0f8fad5bd9cb469fa16570867728950e.quarantine";
        Assert.True(StoragePathProvider.TryParsePromotionName($"{storageName}.promoting", out Guid fileId));
        Assert.Equal(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), fileId);
        Assert.False(StoragePathProvider.TryParseStorageName($"{storageName}.promoting", out _));
        foreach (string? name in new[]
                 {
                     null,
                     storageName,
                     "0f8fad5bd9cb469fa16570867728950e.promoting",
                     $"{storageName.ToUpperInvariant()}.promoting",
                     $"{storageName}.promoting.promoting",
                     $"{storageName}.PROMOTING",
                     ".quarantine.promoting"
                 })
        {
            Assert.False(StoragePathProvider.TryParsePromotionName(name, out _), name);
        }
    }

    [Fact]
    public void GeneratedNames_RoundTripThroughParsers()
    {
        StoragePathProvider provider = CreateProvider();

        for (int iteration = 0; iteration < 100; iteration++)
        {
            Guid fileId = Guid.NewGuid();
            string storageName = provider.CreateStorageName(fileId);
            Assert.True(StoragePathProvider.TryParseStorageName(storageName, out Guid parsed));
            Assert.Equal(fileId, parsed);

            string tempPath = provider.CreateTempPath();
            string tempName = Path.GetFileName(tempPath);
            Assert.True(StoragePathProvider.IsTempName(tempName));
            Assert.Equal(provider.TempRootPath, Path.GetDirectoryName(tempPath));
            Assert.Equal(tempPath, provider.GetTempPath(tempName));
        }
    }

    [Fact]
    public void GetTempPath_RejectsEscapingNames()
    {
        StoragePathProvider provider = CreateProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetTempPath("../escape.tmp"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private StoragePathProvider CreateProvider() => new(
        Options.Create(new StorageOptions { RootPath = Path.Combine(_root, "storage") }),
        new TestHostEnvironment(_root));

    private sealed class TestHostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
