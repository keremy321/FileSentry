using System.Text;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Npgsql;

namespace FileSentry.IntegrationTests;

// Each test has its own database and its own storage, because it starts installations of its own.
public abstract class StorageInstallationTests : IAsyncLifetime
{
    protected static readonly string[] AreaNames = ["temp", "quarantine", "clean"];

    private readonly AuthenticationApiFactory _factory;

    protected string DatabaseName { get; } = $"identity_{Guid.NewGuid():N}";

    protected string DirectoryPath { get; }

    protected string RootPath { get; }

    protected string ConnectionString { get; }

    protected StorageInstallationTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        DirectoryPath = Path.Combine(factory.StorageRootPath, DatabaseName);
        RootPath = Path.Combine(DirectoryPath, "own");
        string shared = factory.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:PostgreSql"]!;
        ConnectionString = new NpgsqlConnectionStringBuilder(shared)
        {
            Database = DatabaseName,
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
        if (Directory.Exists(DirectoryPath))
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }

        await using FileSentryDbContext dbContext = OpenDatabase();
        await dbContext.Database.EnsureDeletedAsync();
    }

    protected IReadOnlyCollection<string> LogMessages => _factory.LogMessages;

    protected string Marker(string area) => Path.Combine(RootPath, area, StorageMarker.FileName);

    protected void AssertMarkers(Guid installationId) => Assert.All(
        AreaNames,
        area => Assert.Equal(
            $"filesentry-storage 1 {area} {installationId:N}\n",
            File.ReadAllText(Marker(area))));

    protected void Start(StorageDisk? disk = null)
    {
        using WebApplicationFactory<Program> host = CreateHost(disk);
        _ = host.Services;
    }

    protected StorageIdentityException AssertRefused(StorageDisk? disk = null)
    {
        var exception = Assert.Throws<StorageIdentityException>(() => Start(disk));
        Assert.DoesNotContain(DirectoryPath, exception.ToString(), StringComparison.Ordinal);
        return exception;
    }

    protected WebApplicationFactory<Program> CreateHost(
        StorageDisk? disk = null,
        TimeProvider? time = null,
        string? connectionString = null) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:PostgreSql"] = connectionString ?? ConnectionString,
                    ["Storage:RootPath"] = RootPath
                }));
            if (disk is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton(disk));
            }

            if (time is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton(time));
            }
        });

    protected FileSentryDbContext OpenDatabase() => new(
        new DbContextOptionsBuilder<FileSentryDbContext>().UseNpgsql(ConnectionString).Options);

    protected async Task ExecuteAsync(string sql)
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        await dbContext.Database.ExecuteSqlRawAsync(sql);
    }

    protected async Task<StorageIdentity> ReadIdentityAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.StorageIdentities.AsNoTracking().SingleAsync();
    }

    protected async Task<bool> AnyIdentityAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.StorageIdentities.AnyAsync();
    }

    protected async Task<string[]> InsertRecordsAsync(FileStorageState state, int count)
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

    // Like a restore of the database of another installation, which can also list files with the same names.
    protected Task ReplaceDatabaseAsync(bool clearRecords = false) => ExecuteAsync(
        (clearRecords ? """DELETE FROM "FileRecords"; """ : string.Empty)
        + $"""UPDATE "StorageIdentities" SET "InstallationId" = '{Guid.NewGuid()}'""");

    protected static void WriteOldFile(string path)
    {
        File.WriteAllText(path, "stored");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
    }

    // Retention is off unless days are given.
    protected static async Task<StorageMaintenanceReport> RunMaintenanceAsync(
        WebApplicationFactory<Program> host,
        int retentionDays = 0)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var runner = ActivatorUtilities.CreateInstance<StorageMaintenanceRunner>(
            scope.ServiceProvider,
            Options.Create(new StorageMaintenanceOptions
            {
                Mode = StorageMaintenanceMode.Enforce,
                ScanFailedRetentionDays = retentionDays,
                DeletedRecordRetentionDays = retentionDays
            }));
        return await runner.RunAsync(default);
    }

    // The ID and every entry of the storage, without following links.
    protected async Task<string> SnapshotAsync()
    {
        var builder = new StringBuilder();
        await using (FileSentryDbContext dbContext = OpenDatabase())
        {
            foreach (StorageIdentity identity in await dbContext.StorageIdentities.AsNoTracking().ToListAsync())
            {
                builder.AppendLine($"{identity.InstallationId}|{identity.CreatedAtUtc.Ticks}|{identity.MarkersCreatedAtUtc?.Ticks}");
            }
        }

        foreach (string path in Directory.Exists(RootPath)
            ? Directory.GetFiles(RootPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : Enumerable.Empty<string>())
        {
            var file = new FileInfo(path);
            builder.AppendLine($"{Path.GetRelativePath(RootPath, path)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{file.LinkTarget}");
        }

        return builder.ToString();
    }

    // The lock keeps its connection, but does not look at the database again.
    protected sealed class WithoutLockChecks : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(
                callback,
                state,
                dueTime == TimeSpan.FromSeconds(10) ? Timeout.InfiniteTimeSpan : dueTime,
                period);
    }

    // Fails to create a marker after the given number of markers, like a full disk or a crash.
    protected sealed class FailingDisk(int finishedMarkers) : StorageDisk
    {
        private int _created;

        public override SafeFileHandle? TryCreateUnnamedFile(string directory) =>
            _created++ < finishedMarkers
                ? base.TryCreateUnnamedFile(directory)
                : throw new IOException("A file could not be created.", 28);
    }
}
