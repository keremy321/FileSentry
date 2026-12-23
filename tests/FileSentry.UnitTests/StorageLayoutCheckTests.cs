using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class StorageLayoutCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-layout-tests",
        Guid.NewGuid().ToString("N"));
    private readonly StoragePathProvider _paths;
    private readonly string _storageName;
    private readonly RecordingLogger _logger = new();

    public StorageLayoutCheckTests()
    {
        _paths = new StoragePathProvider(
            Options.Create(new StorageOptions { RootPath = _root }),
            new TestHostEnvironment(Path.Combine(_root, "content")));
        _storageName = _paths.CreateStorageName(Guid.NewGuid());
    }

    [Fact]
    public void UsableStorage_IsLeftEmpty_WithoutALogEntry()
    {
        StorageLayoutCheck.Run(_paths, _storageName, _logger);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_paths.CleanRootPath));
        Assert.Empty(_logger.Messages);
    }

    // The names are random, so this is only possible if someone else chose the same one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingEntries_AreNeverRemoved(bool underTheTemporaryName)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string path = underTheTemporaryName
            ? _paths.GetPromotionPath(_storageName)
            : _paths.GetCleanPath(_storageName);
        File.WriteAllText(path, "other");

        StorageLayoutCheck.Run(_paths, _storageName, _logger);

        Assert.Equal([path], Directory.GetFileSystemEntries(_paths.CleanRootPath));
        Assert.Equal("other", File.ReadAllText(path));
        Assert.DoesNotContain(_logger.Messages, message => message.Contains(_root, StringComparison.Ordinal));
    }

    [Fact]
    public void MissingCleanStorage_IsLogged_AndDoesNotStopTheStart()
    {
        Directory.Delete(_paths.CleanRootPath);

        StorageLayoutCheck.Run(_paths, _storageName, _logger);

        string message = Assert.Single(_logger.Messages);
        Assert.Contains("could not be checked", message, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, message, StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class TestHostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
