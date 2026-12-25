using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageIdentityStartupTests(AuthenticationApiFactory factory) : StorageInstallationTests(factory)
{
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

    // Building the model takes a large part of the time until the API is ready, and the start waits for this check.
    [Fact]
    public async Task NormalStart_DoesNotBuildTheModelOfEntityFramework()
    {
        Start();
        await using WebApplicationFactory<Program> api = CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.ConfigureDbContext<FileSentryDbContext>(
                options => options.ReplaceService<IModelCustomizer, CountingModelCustomizer>())));
        int before = CountingModelCustomizer.Models;

        _ = api.Services;

        Assert.Equal(before, CountingModelCustomizer.Models);
        // The first query does, so the test would notice it.
        await using AsyncServiceScope scope = api.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>().StorageIdentities.AnyAsync());
        Assert.Equal(before + 1, CountingModelCustomizer.Models);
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
        string own = Path.Combine(RootPath, area);
        string aside = Path.Combine(DirectoryPath, "aside");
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
        string aside = Path.Combine(DirectoryPath, "aside");
        Directory.Move(Path.Combine(RootPath, "clean"), aside);
        Directory.Move(Path.Combine(RootPath, "quarantine"), Path.Combine(RootPath, "clean"));
        Directory.Move(aside, Path.Combine(RootPath, "quarantine"));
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
            string target = Path.Combine(DirectoryPath, "target");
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
        Assert.DoesNotContain(DatabaseName, exception.ToString(), StringComparison.Ordinal);
        await ExecuteAsync("""ALTER TABLE "Hidden" RENAME TO "StorageIdentities" """);
        Start();
    }

    // The container of the database is stopped, or it does not accept connections yet.
    [Theory]
    [InlineData("database.invalid")]
    [InlineData("127.0.0.1")]
    public async Task UnreachableDatabase_StopsTheStartWithAMessage(string host)
    {
        Start();
        string before = await SnapshotAsync();
        int messages = CountMessages();
        await using WebApplicationFactory<Program> api = CreateHost(
            connectionString: $"Host={host};Port=1;Database=x;Username=x;Password=not-in-a-message;Timeout=3");

        var exception = Assert.Throws<StorageIdentityException>(() => api.Services);

        Assert.False(exception.IsConfirmed);
        Assert.DoesNotContain(host, exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(messages + 1, CountMessages());
        Assert.Equal(before, await SnapshotAsync());

        int CountMessages() => LogMessages.Count(message =>
            message.Contains("because the database could not be used to check the storage", StringComparison.Ordinal));
    }

    // A listed file that cannot be checked says nothing about the volume, so it must not look like none.
    [Fact]
    public async Task Upgrade_WithListedFilesThatCannotBeChecked_IsUncertain()
    {
        string stored = Assert.Single(await InsertRecordsAsync(FileStorageState.Clean, count: 1));
        string path = Path.Combine(RootPath, "clean", stored);
        Directory.CreateDirectory(path);

        StorageIdentityException exception = AssertRefused();

        Assert.False(exception.IsConfirmed);
        Assert.False(await AnyIdentityAsync());
        Assert.False(File.Exists(Marker("clean")));
        Directory.Delete(path);
        File.WriteAllText(path, "stored");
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
        Assert.All(AreaNames, directory => Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(RootPath, directory))));
        Assert.StartsWith(before, await SnapshotAsync(), StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(RootPath, area, stored[2]), "stored");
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
        Directory.CreateDirectory(Path.Combine(RootPath, "clean"));
        File.WriteAllText(Path.Combine(RootPath, "clean", stored[0]), "stored");

        Start();

        AssertMarkers((await ReadIdentityAsync()).InstallationId);
    }

    private sealed class CountingModelCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public static int Models;

        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            Interlocked.Increment(ref Models);
            base.Customize(modelBuilder, context);
        }
    }
}
