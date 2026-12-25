using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

// The temp pass with real files. It uses no database, so none is given.
public sealed class StorageTempRetentionTests : IDisposable
{
    private const UnixFileMode ReadOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserExecute;

    private const int AttemptLimit = StorageRetentionService.MaximumTempAttemptsPerPass;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesentry-temp-retention-tests",
        Guid.NewGuid().ToString("N"));
    private readonly ActiveUploadRegistry _activeUploads = new();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly StoragePathProvider _paths;
    private readonly StorageMaintenanceState _state = new();
    private readonly StorageIdentityGate _gate;

    public StorageTempRetentionTests()
    {
        _paths = new StoragePathProvider(
            Options.Create(new StorageOptions { RootPath = _root }),
            new TestHostEnvironment(Path.Combine(_root, "content")));
        _gate = new StorageIdentityGate(
            _paths,
            new RepeatedWarningFilter(TimeProvider.System),
            NullLogger<StorageIdentityGate>.Instance);
        var installationId = Guid.NewGuid();
        foreach (StorageArea area in StorageIdentityPolicy.Areas)
        {
            StorageMarker.Create(_paths.GetAreaPath(area), area, installationId, StorageDisk.Default);
        }

        _gate.Open(new StorageInstallation(installationId, _now));
    }

    [Fact]
    public async Task FilesThatFailBeyondTheAttemptLimit_DoNotStarveOthers()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        // The oldest files cannot be opened. One more than a run may try is followed by a newer
        // file that can be removed.
        string[] failing = [.. Enumerable.Range(0, AttemptLimit + 1)
            .Select(index => CreateTemp(ageMinutes: 100_000 - index))];
        foreach (string path in failing)
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        string newer = CreateTemp(ageMinutes: 200);

        StorageMaintenanceReport first = await RunAsync(limit: 1);

        Assert.Equal(AttemptLimit + 2, first.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(AttemptLimit, first.Detected(StorageFinding.UnverifiableEntry));
        Assert.Equal(0, first.TotalResolved);
        Assert.True(File.Exists(newer));

        StorageMaintenanceReport second = await RunAsync(limit: 2);

        Assert.Equal(1, second.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(AttemptLimit - 1, second.Detected(StorageFinding.UnverifiableEntry));
        Assert.False(File.Exists(newer));

        // The second run ended before this old file, which can be removed now.
        File.SetUnixFileMode(failing[^2], UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(1, (await RunAsync(limit: 2)).Resolved(StorageFinding.ExpiredTempFile));
    }

    [Fact]
    public async Task FailedRemovals_DoNotUseTheLimitForRemovals()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        string[] files = [.. Enumerable.Range(0, 3).Select(index => CreateTemp(ageMinutes: 300 - index))];
        StorageMaintenanceReport failed;
        File.SetUnixFileMode(_paths.TempRootPath, ReadOnlyDirectory);
        try
        {
            failed = await RunAsync(limit: 1);
        }
        finally
        {
            File.SetUnixFileMode(_paths.TempRootPath, ReadOnlyDirectory | UnixFileMode.UserWrite);
        }

        Assert.Equal(files.Length, failed.Detected(StorageFinding.UnverifiableEntry));
        Assert.Equal(0, failed.TotalResolved);

        Assert.Equal(1, (await RunAsync(limit: 1)).TotalResolved);
        Assert.Equal([false, true, true], files.Select(File.Exists));
    }

    [Fact]
    public async Task RegisteredUploads_AreKept_WhileNewerFilesAreRemoved()
    {
        string[] uploads = [.. Enumerable.Range(0, 3).Select(index => CreateTemp(ageMinutes: 300 - index))];
        string abandoned = CreateTemp(ageMinutes: 200);
        foreach (string upload in uploads)
        {
            _ = _activeUploads.Register(Path.GetFileName(upload));
        }

        StorageMaintenanceReport report = await RunAsync(limit: 1);

        Assert.Equal(1, report.TotalResolved);
        Assert.Equal(uploads.Length, report.Detected(StorageFinding.InFlightEntry));
        Assert.False(File.Exists(abandoned));
        Assert.All(uploads, upload => Assert.True(File.Exists(upload)));
    }

    [Theory]
    [InlineData(StorageMaintenanceMode.Enforce)]
    [InlineData(StorageMaintenanceMode.ReportOnly)]
    public async Task ReachedLimit_EndsThePass(StorageMaintenanceMode mode)
    {
        string removable = CreateTemp(ageMinutes: 300);
        using FileStream locked = File.Open(
            CreateTemp(ageMinutes: 200),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        StorageMaintenanceReport report = await RunAsync(limit: 1, mode);

        // The newer file is not checked anymore, so it is not reported as in use.
        Assert.Equal(0, report.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(mode == StorageMaintenanceMode.ReportOnly, File.Exists(removable));

        Assert.Equal(1, (await RunAsync(limit: 2, mode)).Detected(StorageFinding.InFlightEntry));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<StorageMaintenanceReport> RunAsync(
        int limit,
        StorageMaintenanceMode mode = StorageMaintenanceMode.Enforce)
    {
        var report = new StorageMaintenanceReport
        {
            CorrelationId = Guid.NewGuid().ToString("N"),
            Mode = mode
        };
        var run = new StorageMaintenanceRun(
            report,
            new StorageMaintenanceCheck(),
            new StorageMaintenanceOptions { MaximumActionsPerPass = limit },
            _paths,
            _gate,
            TimeProvider.System,
            NullLogger.Instance);

        // Like in the application, each run has its own service.
        var service = new StorageRetentionService(
            dbContext: null!,
            _paths,
            _activeUploads,
            auditWriter: null!,
            _state,
            NullLogger<StorageRetentionService>.Instance);
        await service.CleanTempAsync(run, CancellationToken.None);
        return report;
    }

    private string CreateTemp(int ageMinutes)
    {
        string path = _paths.CreateTempPath();
        File.WriteAllBytes(path, []);
        File.SetLastWriteTimeUtc(path, _now.UtcDateTime.AddMinutes(-ageMinutes));
        return path;
    }

    private sealed class TestHostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
