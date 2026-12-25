using System.Text.RegularExpressions;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Npgsql;

namespace FileSentry.IntegrationTests;

// The command of the operator that accepts storage on purpose.
[Collection(StorageMaintenanceCollection.Name)]
public sealed partial class StorageAcceptCommandTests(AuthenticationApiFactory factory)
    : StorageInstallationTests(factory)
{
    [Theory]
    [InlineData("temp", "missing")]
    [InlineData("quarantine", "missing")]
    [InlineData("clean", "missing")]
    [InlineData("quarantine", "foreign")]
    [InlineData("clean", "foreign")]
    [InlineData("clean", "damaged")]
    [InlineData("clean", "link")]
    public async Task LostVolume_IsAcceptedOnlyWithTheCode_AndNothingElseChanges(string area, string kind)
    {
        Start();
        await InsertRecordsAsync(FileStorageState.Clean, count: 2);
        StorageIdentity identity = await ReadIdentityAsync();
        string outside = LoseVolume(area, kind);
        AssertRefused();
        string before = await SnapshotAsync();
        string records = await DescribeRecordsAsync();

        (int exitCode, string output) = await RunAsync(code: null);
        Assert.Equal(1, exitCode);
        Assert.Contains("lists 2 stored files", output, StringComparison.Ordinal);
        Assert.Contains($"Accepting writes a new marker to: {area}.", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(DirectoryPath, output, StringComparison.Ordinal);
        Assert.DoesNotContain($"{identity.InstallationId:N}", output, StringComparison.Ordinal);
        string code = ReadCode(output);

        Assert.Equal(1, (await RunAsync("00000000")).ExitCode);
        Assert.Equal(1, (await RunAsync(string.Empty)).ExitCode);
        (int enforced, string enforcedOutput) = await RunAsync(code, StorageMaintenanceMode.Enforce);
        Assert.Equal(1, enforced);
        Assert.Contains("ReportOnly", enforcedOutput, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(0, await CountAuditEntriesAsync());
        AssertRefused();

        Assert.Equal(0, (await RunAsync(code)).ExitCode);

        AssertMarkers(identity.InstallationId);
        Assert.Equal("stored elsewhere", File.ReadAllText(outside));
        Assert.Equal("unknown", File.ReadAllText(Path.Combine(RootPath, area, "unknown")));
        Assert.Equal(records, await DescribeRecordsAsync());
        Assert.Equal(1, await CountAuditEntriesAsync());
        string accepted = await SnapshotAsync();

        // Again, with and without the code.
        Assert.Equal(0, (await RunAsync(code)).ExitCode);
        (int repeated, string repeatedOutput) = await RunAsync(code: null);
        Assert.Equal(0, repeated);
        Assert.Contains("nothing to accept", repeatedOutput, StringComparison.Ordinal);
        Assert.Equal(accepted, await SnapshotAsync());
        Assert.Equal(1, await CountAuditEntriesAsync());

        Start();
        Assert.Equal(accepted, await SnapshotAsync());
    }

    // An upgrade with an empty volume: there is no ID yet.
    [Fact]
    public async Task UpgradeWithoutTheListedFiles_CanBeAccepted()
    {
        await InsertRecordsAsync(FileStorageState.Clean, count: 1);
        AssertRefused();

        (int exitCode, string output) = await RunAsync(code: null);
        Assert.Equal(1, exitCode);
        Assert.Contains("None of the listed files is there", output, StringComparison.Ordinal);
        Assert.False(await AnyIdentityAsync());
        Assert.Equal(0, (await RunAsync(ReadCode(output))).ExitCode);

        StorageIdentity identity = await ReadIdentityAsync();
        Assert.NotNull(identity.MarkersCreatedAtUtc);
        Start();
        AssertMarkers(identity.InstallationId);
    }

    // A database from before the upgrade together with volumes that already have markers.
    [Fact]
    public async Task MarkersWithoutAnId_CanBeAccepted()
    {
        Start();
        Guid old = (await ReadIdentityAsync()).InstallationId;
        await ExecuteAsync("""DELETE FROM "StorageIdentities" """);

        Assert.Equal(0, (await RunAsync(ReadCode((await RunAsync(code: null)).Output))).ExitCode);

        Guid accepted = (await ReadIdentityAsync()).InstallationId;
        Assert.NotEqual(old, accepted);
        Start();
        AssertMarkers(accepted);
    }

    // The code belongs to one situation: a different volume needs a new look.
    [Fact]
    public async Task CodeForAnotherSituation_IsRefused()
    {
        Start();
        LoseVolume("clean", "missing");
        string code = ReadCode((await RunAsync(code: null)).Output);
        File.WriteAllText(Marker("clean"), $"filesentry-storage 1 clean {Guid.NewGuid():N}\n");
        string before = await SnapshotAsync();

        (int exitCode, string output) = await RunAsync(code);

        Assert.Equal(1, exitCode);
        Assert.Contains("not the one", output, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task NewInstallation_HasNothingToAccept_AndIsNotChanged()
    {
        Assert.Equal(0, (await RunAsync(code: null)).ExitCode);
        Assert.Equal(0, (await RunAsync("00000000")).ExitCode);

        Assert.False(await AnyIdentityAsync());
        Assert.All(AreaNames, area => Assert.False(File.Exists(Marker(area))));
        Assert.Equal(0, await CountAuditEntriesAsync());
    }

    [Fact]
    public async Task RunningApi_StopsTheCommand_AndTheRunningCommandStopsTheStart()
    {
        await using (WebApplicationFactory<Program> host = CreateHost())
        {
            _ = host.Services;
            LoseVolume("clean", "missing");
            string before = await SnapshotAsync();

            (int exitCode, string output) = await RunAsync(code: null);

            Assert.Equal(1, exitCode);
            Assert.Contains("Stop the API first", output, StringComparison.Ordinal);
            Assert.Equal(before, await SnapshotAsync());
        }

        string code = ReadCode((await RunAsync(code: null)).Output);
        Assert.Equal(0, (await RunAsync(code)).ExitCode);

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT pg_advisory_lock({StorageLockKeys.StorageUseKey})", connection);
        await command.ExecuteNonQueryAsync();
        StorageIdentityException exception = AssertRefused();
        Assert.False(exception.IsConfirmed);
        Assert.Contains(StorageAcceptCommand.CommandArgument, exception.Message, StringComparison.Ordinal);
        await connection.CloseAsync();
        Start();
    }

    // The entry is there although not every marker was written, and the command can run again.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task InterruptedCommand_IsRepeated(int flushes)
    {
        Start();
        LoseVolume("quarantine", "missing");
        LoseVolume("clean", "foreign");
        string code = ReadCode((await RunAsync(code: null)).Output);

        (int exitCode, string output) = await RunAsync(code, disk: new FailingFlush(flushes));

        Assert.Equal(1, exitCode);
        Assert.Contains("run the command again", output, StringComparison.Ordinal);
        Assert.DoesNotContain(DirectoryPath, output, StringComparison.Ordinal);
        Assert.Equal(1, await CountAuditEntriesAsync());
        (int repeated, output) = await RunAsync(code: null);
        if (repeated != 0)
        {
            AssertRefused();
            Assert.Equal(0, (await RunAsync(ReadCode(output))).ExitCode);
        }

        Start();
        AssertMarkers((await ReadIdentityAsync()).InstallationId);
    }

    [Fact]
    public async Task UnusableDatabase_EndsWithAMessage()
    {
        await ExecuteAsync("""ALTER TABLE "StorageIdentities" RENAME TO "Hidden" """);

        (int exitCode, string output) = await RunAsync(code: null);

        Assert.Equal(1, exitCode);
        Assert.Contains("migrations", output, StringComparison.Ordinal);
        Assert.DoesNotContain(DatabaseName, output, StringComparison.Ordinal);
    }

    // PostgreSQL restarted or ended the connection. The API takes the lock again, and notices a database
    // that was replaced meanwhile.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostLock_IsTakenAgain_AndTheIdIsCompared(bool isOtherDatabase)
    {
        await using WebApplicationFactory<Program> host = CreateHost(time: new FastTimers());
        var gate = host.Services.GetRequiredService<StorageIdentityGate>();
        Assert.True(gate.IsVerified());
        int first = await WaitForLockHolderAsync(other: null);
        if (isOtherDatabase)
        {
            await ExecuteAsync($"""UPDATE "StorageIdentities" SET "InstallationId" = '{Guid.NewGuid()}'""");
        }

        await ExecuteAsync($"SELECT pg_terminate_backend({first})");

        await WaitForLockHolderAsync(other: first);
        Assert.Equal(1, (await RunAsync(code: null)).ExitCode);
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (gate.IsVerified() == isOtherDatabase && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(!isOtherDatabase, gate.IsVerified());
    }

    // The database is replaced while the API runs: in place, or together with a restart of PostgreSQL. The
    // API still has the old ID in memory, and in the new database all files look like orphans.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedDatabase_StopsMaintenance_BeforeTheLockIsCheckedAgain(bool losesConnections)
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        string[] files = await WriteOldFilesAsync();
        await ExecuteAsync(ReplaceDatabaseSql);
        if (losesConnections)
        {
            await EndConnectionsAsync();
        }

        StorageMaintenanceReport report = await RunMaintenanceAsync(host);

        Assert.Equal(StorageMaintenanceOutcome.Skipped, report.Outcome);
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    // Something else has the lock, like the command. Until the API has it again, it does not use storage.
    [Fact]
    public async Task LostLock_ClosesTheGate_UntilItIsTakenAgain()
    {
        await using WebApplicationFactory<Program> host = CreateHost(time: new FastTimers());
        var gate = host.Services.GetRequiredService<StorageIdentityGate>();
        int first = await WaitForLockHolderAsync(other: null);
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var takeLock = new NpgsqlCommand(
            $"SELECT pg_advisory_lock({StorageLockKeys.StorageUseKey})", connection);
        Task waiting = takeLock.ExecuteNonQueryAsync();
        await ExecuteAsync($"SELECT pg_terminate_backend({first})");
        await waiting;

        await WaitForGateAsync(isVerified: false);
        await connection.CloseAsync();
        await WaitForGateAsync(isVerified: true);

        async Task WaitForGateAsync(bool isVerified)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (gate.IsVerified() != isVerified && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.Equal(isVerified, gate.IsVerified());
        }
    }

    // Without a restart of PostgreSQL, the regular check of the lock notices it.
    [Fact]
    public async Task DatabaseReplacedInPlace_ClosesTheGate()
    {
        await using WebApplicationFactory<Program> host = CreateHost(time: new FastTimers());
        var gate = host.Services.GetRequiredService<StorageIdentityGate>();
        Assert.True(gate.IsVerified());

        await ExecuteAsync(ReplaceDatabaseSql);

        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (gate.IsVerified() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.False(gate.IsVerified());
    }

    // The files of another database are not in this storage. That must not become a final result.
    [Fact]
    public async Task ReplacedDatabase_StopsTheWorker_BeforeAFileCountsAsMissing()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        _ = host.Services;
        await ExecuteAsync(ReplaceDatabaseSql);
        await InsertRecordsAsync(FileStorageState.Quarantine, count: 1);

        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            Assert.False(await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().ProcessNextAsync(default));
        }

        await using FileSentryDbContext dbContext = OpenDatabase();
        FileRecord record = await dbContext.FileRecords.SingleAsync();
        Assert.Equal(FileRecordStatus.PendingScan, record.Status);
        Assert.Equal(0, record.ScanAttemptCount);
    }

    // The same after each check of a run that has already begun.
    [Fact]
    public async Task DatabaseReplacedDuringMaintenance_StopsTheRunBeforeTheNextRemoval()
    {
        await using WebApplicationFactory<Program> host =
            StorageMaintenanceTestContext.WithControlledGate(CreateHost(), out Func<ControlledStorageGate> gate);
        _ = host.Services;
        string original = $"{(await ReadIdentityAsync()).InstallationId}";
        string[] files = await WriteOldFilesAsync();
        await ExecuteAsync("""DELETE FROM "FileRecords" """);
        gate().Checks = 0;
        Assert.Equal(StorageMaintenanceOutcome.Complete, (await RunMaintenanceAsync(host)).Outcome);
        Assert.All(files, file => Assert.False(File.Exists(file)));
        int checks = gate().Checks;

        for (int check = 1; check < checks; check++)
        {
            await WriteOldFilesAsync();
            await ExecuteAsync("""DELETE FROM "FileRecords" """);
            int? left = null;
            gate().Checks = 0;
            gate().AfterCheck = () =>
            {
                if (gate().Checks == check)
                {
                    using FileSentryDbContext dbContext = OpenDatabase();
                    dbContext.Database.ExecuteSqlRaw(ReplaceDatabaseSql);
                    left = CountFiles();
                }
            };

            StorageMaintenanceReport report = await RunMaintenanceAsync(host);

            gate().AfterCheck = null;
            Assert.NotNull(left);
            // The removal that this check allowed can still happen.
            Assert.InRange(CountFiles(), left.Value - 1, left.Value);
            await ExecuteAsync($"""UPDATE "StorageIdentities" SET "InstallationId" = '{original}'""");
            Directory.GetFiles(Path.Combine(RootPath, "clean"), "*.quarantine").ToList().ForEach(File.Delete);
        }

        int CountFiles() => Directory.GetFiles(Path.Combine(RootPath, "clean"), "*.quarantine").Length;
    }

    // An API whose connection ended does not hold the lock, so the command can run. The API must not take
    // the accepted storage for its own, also not after it has the lock again.
    [Fact]
    public async Task StorageAcceptedWhileTheLockWasLost_StaysClosedUntilTheNextStart()
    {
        await using (WebApplicationFactory<Program> host = CreateHost())
        {
            var gate = host.Services.GetRequiredService<StorageIdentityGate>();
            int first = await WaitForLockHolderAsync(other: null);
            LoseVolume("clean", "missing");
            string foreign = Path.Combine(RootPath, "clean", $"{Guid.NewGuid():N}.quarantine");
            WriteOldFile(foreign);
            await EndConnectionsAsync();
            Assert.Equal(0, (await RunAsync(ReadCode((await RunAsync(code: null)).Output))).ExitCode);

            Assert.Equal(StorageMaintenanceOutcome.Skipped, (await RunMaintenanceAsync(host)).Outcome);
            await WaitForLockHolderAsync(other: first);
            await Task.Delay(500);
            Assert.False(gate.IsVerified());
            Assert.Equal(StorageMaintenanceOutcome.Skipped, (await RunMaintenanceAsync(host)).Outcome);
            Assert.True(File.Exists(foreign));
        }

        Start();
    }

    // Losing the same area again looks the same, but needs a new decision.
    [Fact]
    public async Task EachCode_WorksOnce()
    {
        Start();
        LoseVolume("clean", "missing");
        string code = ReadCode((await RunAsync(code: null)).Output);
        Assert.Equal(0, (await RunAsync(code)).ExitCode);
        LoseVolume("clean", "missing");

        (int exitCode, string output) = await RunAsync(code);

        Assert.Equal(1, exitCode);
        Assert.Contains("not the one", output, StringComparison.Ordinal);
        AssertRefused();
    }

    private static string ReplaceDatabaseSql =>
        $"""DELETE FROM "FileRecords"; UPDATE "StorageIdentities" SET "InstallationId" = '{Guid.NewGuid()}'""";

    private async Task<string[]> WriteOldFilesAsync()
    {
        string[] files =
        [
            .. (await InsertRecordsAsync(FileStorageState.Clean, count: 3))
                .Select(name => Path.Combine(RootPath, "clean", name))
        ];
        Array.ForEach(files, WriteOldFile);
        return files;
    }

    private static void WriteOldFile(string path)
    {
        File.WriteAllText(path, "stored");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
    }

    private Task EndConnectionsAsync() => ExecuteAsync(
        """
        SELECT pg_terminate_backend(pid) FROM pg_stat_activity
        WHERE datname = current_database() AND pid <> pg_backend_pid()
        """);

    private static async Task<StorageMaintenanceReport> RunMaintenanceAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var runner = ActivatorUtilities.CreateInstance<StorageMaintenanceRunner>(
            scope.ServiceProvider,
            Options.Create(new StorageMaintenanceOptions { Mode = StorageMaintenanceMode.Enforce }));
        return await runner.RunAsync(default);
    }

    private async Task<int> WaitForLockHolderAsync(int? other)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            await using FileSentryDbContext dbContext = OpenDatabase();
            int holder = await dbContext.Database.SqlQuery<int>(
                $"""
                SELECT pid AS "Value" FROM pg_locks
                WHERE locktype = 'advisory' AND mode = 'ShareLock' AND granted
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                """).FirstOrDefaultAsync();
            if (holder != 0 && holder != other)
            {
                return holder;
            }

            Assert.True(DateTime.UtcNow < deadline, "No API holds the lock.");
            await Task.Delay(50);
        }
    }

    // Replaces the volume with one that has a file of its own. Returns a file outside of storage.
    private string LoseVolume(string area, string kind)
    {
        string path = Path.Combine(RootPath, area);
        Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "unknown"), "unknown");
        string outside = Path.Combine(DirectoryPath, "outside");
        File.WriteAllText(outside, "stored elsewhere");
        switch (kind)
        {
            case "foreign":
                File.WriteAllText(Marker(area), $"filesentry-storage 1 {area} {Guid.NewGuid():N}\n");
                break;
            case "damaged":
                File.WriteAllText(Marker(area), "damaged");
                break;
            case "link":
                File.CreateSymbolicLink(Marker(area), outside);
                break;
        }

        return outside;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(
        string? code,
        StorageMaintenanceMode mode = StorageMaintenanceMode.ReportOnly,
        StorageDisk? disk = null)
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        var paths = new StoragePathProvider(
            Options.Create(new StorageOptions { RootPath = RootPath }), new TestEnvironment(DirectoryPath));
        var command = new StorageAcceptCommand(
            dbContext,
            new StorageIdentityReader(dbContext, paths),
            paths,
            new AuditEventWriter(dbContext, TimeProvider.System),
            Options.Create(new StorageMaintenanceOptions { Mode = mode }),
            TimeProvider.System,
            disk);
        using var output = new StringWriter();
        int exitCode = await command.RunAsync(code, output, default);
        return (exitCode, output.ToString());
    }

    private static string ReadCode(string output)
    {
        Match match = CodePattern().Match(output);
        Assert.True(match.Success, output);
        return match.Groups[1].Value;
    }

    [GeneratedRegex("--accept-storage ([0-9a-f]{8})")]
    private static partial Regex CodePattern();

    private async Task<int> CountAuditEntriesAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.AuditEvents.CountAsync(entry => entry.EventType == AuditEventType.StorageAccepted);
    }

    private async Task<string> DescribeRecordsAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        List<FileRecord> records = await dbContext.FileRecords.AsNoTracking().OrderBy(record => record.Id).ToListAsync();
        return string.Join('\n', records.Select(record =>
            $"{record.Id}|{record.Status}|{record.StorageState}|{record.UpdatedAtUtc.Ticks}"));
    }

    private sealed class FailingFlush(int successful) : StorageDisk
    {
        private int _flushes;

        public override void Flush(SafeFileHandle handle)
        {
            if (_flushes++ == successful)
            {
                throw new StorageFlushException(5);
            }

            base.Flush(handle);
        }
    }

    // Every timer fires soon, so the test does not wait for the interval.
    private sealed class FastTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(
                callback,
                state,
                dueTime == TimeSpan.FromSeconds(10) || dueTime == TimeSpan.FromSeconds(1)
                    ? TimeSpan.FromMilliseconds(100)
                    : dueTime,
                period);
    }

    private sealed class TestEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.IntegrationTests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
