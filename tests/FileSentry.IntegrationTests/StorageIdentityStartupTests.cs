using System.Text;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using Npgsql;

namespace FileSentry.IntegrationTests;

// Each test has its own database and its own storage, because it starts installations of its own.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageIdentityStartupTests : IAsyncLifetime
{
    private static readonly string[] AreaNames = ["temp", "quarantine", "clean"];

    private readonly AuthenticationApiFactory _factory;
    private readonly string _database = $"identity_{Guid.NewGuid():N}";
    private readonly string _directory;
    private readonly string _root;
    private readonly string _connectionString;

    public StorageIdentityStartupTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _directory = Path.Combine(factory.StorageRootPath, _database);
        _root = Path.Combine(_directory, "own");
        string shared = factory.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:PostgreSql"]!;
        _connectionString = new NpgsqlConnectionStringBuilder(shared)
        {
            Database = _database,
            Pooling = false
        }.ToString();
    }

    public async Task InitializeAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        await dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        await using FileSentryDbContext dbContext = OpenDatabase();
        await dbContext.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task FirstStart_CreatesTheIdAndTheMarkers_AndLaterStartsChangeNothing()
    {
        Start();

        StorageIdentity identity = await ReadIdentityAsync();
        Assert.NotNull(identity.MarkersCreatedAtUtc);
        AssertMarkers(identity.InstallationId);
        string before = await SnapshotAsync();

        Start();
        Start();

        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InterruptedFirstStart_IsRepairedByTheNextOne(int finishedMarkers)
    {
        StorageIdentityException exception = AssertRefused(new FailingDisk(finishedMarkers));

        Assert.False(exception.IsConfirmed);
        StorageIdentity interrupted = await ReadIdentityAsync();
        Assert.Null(interrupted.MarkersCreatedAtUtc);
        Assert.Equal(finishedMarkers, AreaNames.Count(area => File.Exists(Marker(area))));

        Start();

        StorageIdentity identity = await ReadIdentityAsync();
        Assert.Equal(interrupted.InstallationId, identity.InstallationId);
        Assert.NotNull(identity.MarkersCreatedAtUtc);
        AssertMarkers(identity.InstallationId);
    }

    // The crash was after the last marker and before the note in the database.
    [Fact]
    public async Task MissingNoteInTheDatabase_IsRepairedByTheNextStart()
    {
        Start();
        StorageIdentity identity = await ReadIdentityAsync();
        await ExecuteAsync("""UPDATE "StorageIdentities" SET "MarkersCreatedAtUtc" = NULL""");

        Start();

        Assert.NotNull((await ReadIdentityAsync()).MarkersCreatedAtUtc);
        AssertMarkers(identity.InstallationId);
    }

    [Fact]
    public async Task ApisThatStartAtTheSameTime_AgreeOnOneId()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Start())));

        AssertMarkers((await ReadIdentityAsync()).InstallationId);
    }

    [Theory]
    [InlineData("temp", "Temp")]
    [InlineData("quarantine", "Quarantine")]
    [InlineData("clean", "Clean")]
    public async Task EmptyOrForeignVolume_StopsEveryStart_UntilTheRightOneIsBack(string area, string name)
    {
        Start();
        string own = Path.Combine(_root, area);
        string aside = Path.Combine(_directory, "aside");
        foreach (bool foreign in new[] { false, true })
        {
            Directory.Move(own, aside);
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, $"{Guid.NewGuid():N}.quarantine"), "someone else");
            if (foreign)
            {
                File.WriteAllText(Marker(area), $"filesentry-storage 1 {area} {Guid.NewGuid():N}\n");
            }

            string before = await SnapshotAsync();
            for (int start = 0; start < 3; start++)
            {
                StorageIdentityException exception = AssertRefused();
                Assert.True(exception.IsConfirmed);
                Assert.Contains(name, exception.Message, StringComparison.Ordinal);
            }

            Assert.Equal(before, await SnapshotAsync());
            Directory.Delete(own, recursive: true);
            Directory.Move(aside, own);
            Start();
        }
    }

    [Fact]
    public async Task SwappedVolumes_StopTheStart()
    {
        Start();
        string aside = Path.Combine(_directory, "aside");
        Directory.Move(Path.Combine(_root, "clean"), aside);
        Directory.Move(Path.Combine(_root, "quarantine"), Path.Combine(_root, "clean"));
        Directory.Move(aside, Path.Combine(_root, "quarantine"));
        string before = await SnapshotAsync();

        Assert.True(AssertRefused().IsConfirmed);

        Assert.Equal(before, await SnapshotAsync());
    }

    // For example a database from before the upgrade together with the current volumes.
    [Fact]
    public async Task MarkersWithoutAnIdInTheDatabase_StopTheStart()
    {
        Start();
        await ExecuteAsync("""DELETE FROM "StorageIdentities" """);
        string before = await SnapshotAsync();

        Assert.True(AssertRefused().IsConfirmed);
        Assert.True(AssertRefused().IsConfirmed);

        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData("content")]
    [InlineData("link")]
    [InlineData("access")]
    public async Task UnreadableMarker_IsUncertain_AndChangesNothing(string kind)
    {
        Start();
        string marker = Marker("clean");
        byte[] content = File.ReadAllBytes(marker);
        if (kind == "content")
        {
            File.WriteAllText(marker, "damaged");
        }
        else if (kind == "link")
        {
            string target = Path.Combine(_directory, "target");
            File.WriteAllBytes(target, content);
            File.Delete(marker);
            File.CreateSymbolicLink(marker, target);
        }
        else if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(marker, UnixFileMode.None);
        }

        if (kind == "access" && Environment.IsPrivilegedProcess)
        {
            return;
        }

        string before = await SnapshotAsync();
        StorageIdentityException exception = AssertRefused();
        Assert.False(exception.IsConfirmed);
        Assert.Contains("uncertain", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());

        File.Delete(marker);
        File.WriteAllBytes(marker, content);
        Start();
    }

    [Fact]
    public async Task UnreadableId_IsUncertain_AndChangesNothing()
    {
        Start();
        await ExecuteAsync("""ALTER TABLE "StorageIdentities" RENAME TO "Hidden" """);

        StorageIdentityException exception = AssertRefused();

        Assert.False(exception.IsConfirmed);
        Assert.DoesNotContain(_database, exception.ToString(), StringComparison.Ordinal);
        await ExecuteAsync("""ALTER TABLE "Hidden" RENAME TO "StorageIdentities" """);
        Start();
    }

    // An upgrade: there is no ID and no marker, but the database lists files.
    [Theory]
    [InlineData(FileStorageState.Quarantine, "quarantine", "Quarantine")]
    [InlineData(FileStorageState.Clean, "clean", "Clean")]
    public async Task Upgrade_NeedsOneOfTheListedFiles(FileStorageState state, string area, string name)
    {
        string[] stored = await InsertRecordsAsync(state, count: 3);
        string before = await SnapshotAsync();

        for (int start = 0; start < 2; start++)
        {
            StorageIdentityException exception = AssertRefused();
            Assert.True(exception.IsConfirmed);
            Assert.Contains(name, exception.Message, StringComparison.Ordinal);
            Assert.False(await AnyIdentityAsync());
        }

        // The refused start created only the empty directories.
        Assert.All(AreaNames, directory => Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_root, directory))));
        Assert.StartsWith(before, await SnapshotAsync(), StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(_root, area, stored[2]), "stored");
        Start();

        AssertMarkers((await ReadIdentityAsync()).InstallationId);
    }

    // The ID exists after a crash, but that must not make other storage acceptable.
    [Fact]
    public async Task InterruptedFirstStart_DoesNotAcceptStorageWithoutTheListedFiles()
    {
        AssertRefused(new FailingDisk(finishedMarkers: 0));
        await InsertRecordsAsync(FileStorageState.Clean, count: 1);

        Assert.True(AssertRefused().IsConfirmed);
        Assert.True(AssertRefused().IsConfirmed);

        Assert.All(AreaNames, area => Assert.False(File.Exists(Marker(area))));
        Assert.Null((await ReadIdentityAsync()).MarkersCreatedAtUtc);
    }

    // A promotion that crashed before its commit: the record says quarantine, the file is in clean.
    [Fact]
    public async Task Upgrade_AfterAnInterruptedPromotion_Starts()
    {
        string[] stored = await InsertRecordsAsync(FileStorageState.Quarantine, count: 1);
        Directory.CreateDirectory(Path.Combine(_root, "clean"));
        File.WriteAllText(Path.Combine(_root, "clean", stored[0]), "stored");

        Start();

        AssertMarkers((await ReadIdentityAsync()).InstallationId);
    }

    private string Marker(string area) => Path.Combine(_root, area, StorageMarker.FileName);

    private void AssertMarkers(Guid installationId) => Assert.All(
        AreaNames,
        area => Assert.Equal(
            $"filesentry-storage 1 {area} {installationId:N}\n",
            File.ReadAllText(Marker(area))));

    private void Start(StorageDisk? disk = null)
    {
        using WebApplicationFactory<Program> host = CreateHost(disk);
        _ = host.Services;
    }

    private StorageIdentityException AssertRefused(StorageDisk? disk = null)
    {
        var exception = Assert.Throws<StorageIdentityException>(() => Start(disk));
        Assert.DoesNotContain(_directory, exception.ToString(), StringComparison.Ordinal);
        return exception;
    }

    private WebApplicationFactory<Program> CreateHost(StorageDisk? disk) => _factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PostgreSql"] = _connectionString,
                ["Storage:RootPath"] = _root
            }));
        if (disk is not null)
        {
            builder.ConfigureTestServices(services => services.AddSingleton(disk));
        }
    });

    private FileSentryDbContext OpenDatabase() => new(
        new DbContextOptionsBuilder<FileSentryDbContext>().UseNpgsql(_connectionString).Options);

    private async Task ExecuteAsync(string sql)
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        await dbContext.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<StorageIdentity> ReadIdentityAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.StorageIdentities.AsNoTracking().SingleAsync();
    }

    private async Task<bool> AnyIdentityAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.StorageIdentities.AnyAsync();
    }

    private async Task<string[]> InsertRecordsAsync(FileStorageState state, int count)
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        var owner = new ApplicationUser { Id = Guid.NewGuid(), UserName = "owner", CreatedAtUtc = DateTimeOffset.UtcNow };
        dbContext.Users.Add(owner);
        FileRecord[] records =
        [
            .. Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).Select(id => new FileRecord
            {
                Id = id,
                OwnerId = owner.Id,
                OriginalFileName = "report.pdf",
                StorageName = $"{id:N}.quarantine",
                StorageState = state,
                Status = state == FileStorageState.Clean ? FileRecordStatus.Clean : FileRecordStatus.PendingScan,
                SizeBytes = 6,
                Sha256 = new string('a', 64),
                DetectedMediaType = "application/pdf",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            })
        ];
        dbContext.FileRecords.AddRange(records);
        await dbContext.SaveChangesAsync();
        return [.. records.Select(record => record.StorageName)];
    }

    // The ID and every entry of the storage, without following links.
    private async Task<string> SnapshotAsync()
    {
        var builder = new StringBuilder();
        await using (FileSentryDbContext dbContext = OpenDatabase())
        {
            foreach (StorageIdentity identity in await dbContext.StorageIdentities.AsNoTracking().ToListAsync())
            {
                builder.AppendLine($"{identity.InstallationId}|{identity.CreatedAtUtc.Ticks}|{identity.MarkersCreatedAtUtc?.Ticks}");
            }
        }

        foreach (string path in Directory.Exists(_root)
            ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : Enumerable.Empty<string>())
        {
            var file = new FileInfo(path);
            builder.AppendLine($"{Path.GetRelativePath(_root, path)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{file.LinkTarget}");
        }

        return builder.ToString();
    }

    // Fails to create a marker after the given number of markers, like a full disk or a crash.
    private sealed class FailingDisk(int finishedMarkers) : StorageDisk
    {
        private int _created;

        public override SafeFileHandle? TryCreateUnnamedFile(string directory) =>
            _created++ < finishedMarkers
                ? base.TryCreateUnnamedFile(directory)
                : throw new IOException("A file could not be created.", 28);
    }
}
