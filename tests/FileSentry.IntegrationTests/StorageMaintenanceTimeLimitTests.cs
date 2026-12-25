using System.Globalization;
using System.Text.RegularExpressions;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// A time limit that is far too short: every run ends after its first step, so one check needs as
// many runs as it has steps.
[Collection(StorageMaintenanceCollection.Name)]
public sealed partial class StorageMaintenanceTimeLimitTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    // One run each for the temp pass and the records pass comes before the quarantine pass.
    private const int RunsBeforeQuarantine = 2;
    private const int Partitions = 16;
    private const int FilesPerPartition = 3;

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly SteppingClock _clock = new() { Step = TimeSpan.FromMinutes(2) };

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    // Each part of the directory has fewer candidates than the limit, the complete one has more.
    [Theory]
    [InlineData(StorageArea.Quarantine)]
    [InlineData(StorageArea.Clean)]
    public async Task CandidatesAboveTheLimit_SpreadOverAllParts_AreNeverRemoved(StorageArea area)
    {
        string[] files = CreateFilesInEachPartition(area, Old);
        using WebApplicationFactory<Program> host = CreateHost();

        for (int check = 0; check < 2; check++)
        {
            List<StorageMaintenanceReport> runs = await RunCheckAsync(host, FilesPerPartition + 1);

            Assert.True(runs.Count > Partitions, $"The check took only {runs.Count} runs.");
            Assert.Equal(1, runs[^1].Detected(StorageFinding.CircuitOpen));
            Assert.Equal(files.Length, runs[^1].Detected(StorageFinding.OrphanedFile));
            Assert.Equal(0, runs[^1].TotalResolved);
            Assert.All(files, file => Assert.True(File.Exists(file)));
        }

        Assert.Empty(await _context.LoadAuditsAsync());
    }

    [Theory]
    [InlineData(StorageArea.Quarantine)]
    [InlineData(StorageArea.Clean)]
    public async Task CandidatesWithinTheLimit_AreAllRemovedExactlyOnce(StorageArea area)
    {
        string[] files = CreateFilesInEachPartition(area, Old);
        using WebApplicationFactory<Program> host = CreateHost();

        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, files.Length);

        Assert.Equal(files.Length, runs[^1].Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(files.Length, runs[^1].Detected(StorageFinding.OrphanedFile));
        AssertAtMostOneRemovalPerRun(runs);
        // The first removal came after the complete listing.
        Assert.True(runs.FindIndex(run => run.TotalResolved > 0) >= Partitions);
        Assert.All(files, file => Assert.False(File.Exists(file)));
        List<AuditEvent> audits = await _context.LoadAuditsAsync();
        Assert.Equal(files.Length, audits.Count);
        Assert.Equal(files.Length, audits.Select(audit => audit.FileRecordId).Distinct().Count());
    }

    // The last part alone has fewer files than the limit. The parts before it were listed when none of
    // their files was a candidate.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyFilesThatBecomeCandidatesDuringTheListing_AreNotRemoved(bool byAge)
    {
        string[] files = CreateFilesInEachPartition(StorageArea.Quarantine, TimeSpan.FromMinutes(MinimumAgeMinutes - 5));
        using WebApplicationFactory<Program> host = CreateHost();
        StorageMaintenanceReport? last = null;
        for (int run = 0; run < RunsBeforeQuarantine + Partitions - 1; run++)
        {
            last = await RunOnceAsync(host, FilesPerPartition + 1);
        }

        Assert.Equal(StorageMaintenanceOutcome.Incomplete, last!.Outcome);
        Assert.Equal(files.Length - FilesPerPartition, last.Detected(StorageFinding.RecentEntry));
        if (byAge)
        {
            _clock.Offset = TimeSpan.FromMinutes(10);
        }
        else
        {
            // Like files of a backup that keep their old dates.
            Assert.All(files, file => SetAge(file, Old));
        }

        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, FilesPerPartition + 1);

        Assert.Equal(1, runs[^1].Detected(StorageFinding.CircuitOpen));
        Assert.Equal(files.Length, runs[^1].Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, runs[^1].TotalResolved);
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    // The second listing is almost finished, so its count stays within the limit.
    [Fact]
    public async Task FilesThatBecomeCandidatesDuringTheSecondListing_AreNotRemoved()
    {
        string[] files = CreateFilesInEachPartition(StorageArea.Quarantine, TimeSpan.Zero);
        string inBothListings = CreateOrphan('0');
        using WebApplicationFactory<Program> host = CreateHost(entriesPerPartition: 10);
        for (int run = 0; run < RunsBeforeQuarantine + (2 * Partitions) - 1; run++)
        {
            Assert.Equal(0, (await RunOnceAsync(host, FilesPerPartition + 1)).TotalResolved);
        }

        Assert.All(files, file => SetAge(file, Old));

        StorageMaintenanceReport last = (await RunCheckAsync(host, FilesPerPartition + 1))[^1];

        Assert.Equal(0, last.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(FilesPerPartition + 1, last.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(1, last.TotalResolved);
        Assert.False(File.Exists(inBothListings));
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public async Task CandidatesThatChangeBeforeTheSecondListing_AreStillReported()
    {
        string hardLinked = CreateOrphan('1');
        string touched = CreateOrphan('2');
        string replacedByLink = CreateOrphan('3');
        string unchanged = CreateOrphan('4');
        string outside = Path.Combine(_context.OutsideRootPath, "outside");
        using WebApplicationFactory<Program> host = CreateHost(entriesPerPartition: 1);
        for (int run = 0; run < RunsBeforeQuarantine + Partitions; run++)
        {
            Assert.Equal(0, (await RunOnceAsync(host, 4)).TotalResolved);
        }

        CreateHardLink(hardLinked, outside);
        SetAge(touched, TimeSpan.Zero);
        File.Delete(replacedByLink);
        File.CreateSymbolicLink(replacedByLink, outside);

        StorageMaintenanceReport last = (await RunCheckAsync(host, 4))[^1];

        Assert.Equal(1, last.Detected(StorageFinding.UnverifiableEntry));
        Assert.Equal(1, last.Detected(StorageFinding.RecentEntry));
        Assert.Equal(1, last.Detected(StorageFinding.UnexpectedEntry));
        Assert.Equal(1, last.TotalResolved);
        Assert.False(File.Exists(unchanged));
        Assert.All([hardLinked, touched, replacedByLink, outside], file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public async Task AnAreaReplacedDuringTheRemovals_StopsThem()
    {
        string[] files = CreateFilesInEachPartition(StorageArea.Quarantine, Old);
        string root = factory.QuarantineRootPath;
        string moved = root + "-moved";
        int processed = 0;
        using WebApplicationFactory<Program> host = CreateHost(1000, new CommandPauseInterceptor(command =>
        {
            if (command.CommandText.Contains("pg_try_advisory_xact_lock", StringComparison.Ordinal)
                && ++processed == 2)
            {
                Directory.Move(root, moved);
                Directory.CreateSymbolicLink(root, moved);
            }

            return false;
        }));
        try
        {
            StorageMaintenanceReport run = await _context.EnforceAsync(
                options => options.MaximumRunMinutes = 1440, host.Services);

            Assert.Equal(StorageMaintenanceOutcome.Incomplete, run.Outcome);
            Assert.Equal(1, run.Detected(StorageFinding.UnverifiableRoot));
            Assert.Equal(1, run.TotalResolved);
            // The files after the second one were not even looked at.
            Assert.Equal(2, processed);
            Assert.Equal(files.Length - 1, StoredFiles(moved).Length);
        }
        finally
        {
            Directory.Delete(root);
            Directory.Move(moved, root);
        }
    }

    [Fact]
    public async Task APartLeftUncheckedInAnEarlierRun_KeepsTheCheckIncomplete()
    {
        // The position behind this time stamp cannot be saved, so the cleanup of failed scans stops. A
        // later run then finishes the check.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord record = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine);
        record.ScanCompletedAtUtc = DateTimeOffset.UtcNow.AddDays(-3);
        await _context.InsertAsync(record);
        await using (DatabaseSession session = await _context.OpenSessionAsync())
        {
            await session.ExecuteAsync(
                """UPDATE "FileRecords" SET "ScanCompletedAtUtc" = TIMESTAMPTZ '0001-01-01 00:00:00+00' WHERE "Id" = @id""",
                ("id", record.Id));
        }

        using WebApplicationFactory<Program> host = CreateHost();
        var runs = new List<StorageMaintenanceReport>();
        do
        {
            Assert.InRange(runs.Count, 0, 20);
            runs.Add(await RunOnceAsync(host, 10, configure: options => options.ScanFailedRetentionDays = 1));
            Assert.Equal(StorageMaintenanceOutcome.Incomplete, runs[^1].Outcome);
        }
        while (!HasLogged(runs[^1], "the next run starts again"));

        Assert.True(HasLogged(runs[^2], "cursor did not advance"));
        Assert.False(HasLogged(runs[^1], "cursor did not advance"));

        bool HasLogged(StorageMaintenanceReport run, string text) => factory.LogMessages.Any(message =>
            message.Contains(run.CorrelationId, StringComparison.Ordinal)
            && message.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApprovedFiles_AreCheckedAgainDirectlyBeforeTheRemoval()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid[] ids = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        foreach (Guid id in ids)
        {
            WriteFile(_context.QuarantinePath(id), 16, Old);
        }

        using WebApplicationFactory<Program> host = CreateHost(entriesPerPartition: 100);
        StorageMaintenanceReport run;
        do
        {
            run = await RunOnceAsync(host, maximumActions: 10);
        }
        while (run.TotalResolved == 0);

        Guid[] waiting = [.. ids.Where(id => File.Exists(_context.QuarantinePath(id)))];
        Assert.Equal(ids.Length - 1, waiting.Length);
        (Guid charged, Guid touched, Guid locked, Guid unchanged) = (waiting[0], waiting[1], waiting[2], waiting[3]);
        FileRecord record = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Quarantine);
        record.Id = charged;
        record.StorageName = Path.GetFileName(_context.QuarantinePath(charged));
        await _context.InsertAsync(record);
        SetAge(_context.QuarantinePath(touched), TimeSpan.Zero);
        await using DatabaseSession upload = await _context.OpenSessionAsync();
        await upload.ExecuteAsync("SELECT pg_advisory_lock(@key)", ("key", StorageLockKeys.GetFileKey(locked)));
        Guid later = Guid.NewGuid();
        WriteFile(_context.QuarantinePath(later), 16, Old);

        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, 10);

        Assert.Equal(2, runs[^1].Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, runs[^1].Detected(StorageFinding.RecentEntry));
        Assert.Equal(1, runs[^1].Detected(StorageFinding.InFlightEntry));
        Assert.False(File.Exists(_context.QuarantinePath(unchanged)));
        // A file that appeared later belongs to the next check.
        Assert.All(
            [charged, touched, locked, later],
            id => Assert.True(File.Exists(_context.QuarantinePath(id))));

        Assert.Equal(1, (await RunCheckAsync(host, 10))[^1].Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(_context.QuarantinePath(later)));
    }

    [Fact]
    public async Task EveryRecordAndEveryFile_IsCheckedExactlyOnce()
    {
        // More than two pages of records.
        const int RecordCount = 1100;
        Guid ownerId = await _context.CreateOwnerAsync();
        await _context.InsertAsync([.. Enumerable.Range(0, RecordCount)
            .Select(_ => NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean))]);
        string[] files = CreateFilesInEachPartition(StorageArea.Quarantine, TimeSpan.Zero);
        string[] unexpected = ["0", "a", "A0", "fff", "zz.pdf", "-", "é", $"{Guid.NewGuid():N}.pdf"];
        foreach (string name in unexpected)
        {
            WriteFile(Path.Combine(factory.QuarantineRootPath, name), 1, Old);
        }

        for (int index = 0; index < 3; index++)
        {
            WriteFile(_context.NewTempPath(), 1, Old + TimeSpan.FromMinutes(index));
        }

        // 256 parts, most of them empty.
        using WebApplicationFactory<Program> host = CreateHost(entriesPerPartition: 1);

        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, maximumActions: 2);

        Assert.True(runs.Count > 256, $"The check took only {runs.Count} runs.");
        StorageMaintenanceReport last = runs[^1];
        Assert.Equal(RecordCount, last.Detected(StorageFinding.MissingBytes));
        Assert.Equal(files.Length, last.Detected(StorageFinding.RecentEntry));
        Assert.Equal(unexpected.Length, last.Detected(StorageFinding.UnexpectedEntry));
        // The limit belongs to the check and not to each of its runs.
        Assert.Equal(2, last.Resolved(StorageFinding.ExpiredTempFile));
    }

    [Theory]
    [InlineData(StorageMaintenanceMode.Enforce)]
    [InlineData(StorageMaintenanceMode.ReportOnly)]
    public async Task EachHashedFile_IsAStep_AndAllRunsShareTheLimit(StorageMaintenanceMode mode)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord[] records = [.. Enumerable.Range(0, 5).Select(index =>
        {
            DateTimeOffset completedAt = DateTimeOffset.UtcNow.AddDays(-10 - index);
            FileRecord record = NewRecord(
                ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 32, completedAt);
            record.ScanCompletedAtUtc = completedAt;
            return record;
        })];
        await _context.InsertAsync([.. records]);
        // The oldest one is damaged, so it does not count against the limit.
        File.WriteAllBytes(_context.QuarantinePath(records[4].Id), [.. Enumerable.Repeat((byte)1, 32)]);
        foreach (FileRecord record in records[..4])
        {
            WriteFile(_context.QuarantinePath(record.Id), 32, Old);
        }

        using WebApplicationFactory<Program> host = CreateHost();

        List<StorageMaintenanceReport> runs = await RunCheckAsync(
            host, maximumActions: 3, mode, options => options.ScanFailedRetentionDays = 1);

        Assert.Equal(1, runs[^1].Detected(StorageFinding.ContentMismatch));
        Assert.Equal(3, runs[^1].Detected(StorageFinding.ExpiredFailedScan));
        Assert.All(runs.Zip(runs.Skip(1)), pair => Assert.InRange(
            Hashed(pair.Second) - Hashed(pair.First), 0, 1));
        bool enforce = mode == StorageMaintenanceMode.Enforce;
        Assert.Equal(enforce ? 3 : 0, runs[^1].TotalResolved);
        Assert.Equal(
            [true, !enforce, !enforce, !enforce, true],
            records.Select(record => File.Exists(_context.QuarantinePath(record.Id))));

        static long Hashed(StorageMaintenanceReport report) =>
            report.Detected(StorageFinding.ContentMismatch) + report.Detected(StorageFinding.ExpiredFailedScan);
    }

    [Theory]
    [InlineData("failed", false)]
    [InlineData("stopped", false)]
    [InlineData("unverifiable", false)]
    [InlineData("other storage", false)]
    [InlineData("skipped", true)]
    public async Task AnInterruptedCheck_StartsAgain_UnlessTheRunOnlyWaited(string interruption, bool continues)
    {
        CreateFilesInEachPartition(StorageArea.Quarantine, TimeSpan.Zero);
        using var stopping = new CancellationTokenSource();
        bool interrupt = false;
        using WebApplicationFactory<Program> host = CreateHost(interceptors: new CommandPauseInterceptor(command =>
        {
            if (!interrupt || !command.CommandText.Contains("\"StorageName\"", StringComparison.Ordinal))
            {
                return false;
            }

            if (interruption == "stopped")
            {
                stopping.Cancel();
                stopping.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("Simulated failure.");
        }));
        StorageMaintenanceReport before = await RunOnceAsync(host, 1);
        while (before.Detected(StorageFinding.RecentEntry) == 0)
        {
            before = await RunOnceAsync(host, 1);
        }

        switch (interruption)
        {
            case "failed" or "stopped":
                interrupt = true;
                await Assert.ThrowsAnyAsync<Exception>(() => _context.RunAsync(
                    StorageMaintenanceMode.Enforce, OneMinute, host.Services, stopping.Token));
                interrupt = false;
                break;
            case "unverifiable" or "other storage":
                string moved = factory.CleanRootPath + "-moved";
                Directory.Move(factory.CleanRootPath, moved);
                bool isLink = interruption == "unverifiable";
                if (isLink)
                {
                    // The marker is still found, but an area that is a link is not trusted.
                    Directory.CreateSymbolicLink(factory.CleanRootPath, moved);
                }

                try
                {
                    Assert.Equal(
                        isLink ? StorageMaintenanceOutcome.Incomplete : StorageMaintenanceOutcome.Skipped,
                        (await RunOnceAsync(host, 1)).Outcome);
                }
                finally
                {
                    if (isLink)
                    {
                        Directory.Delete(factory.CleanRootPath);
                    }

                    Directory.Move(moved, factory.CleanRootPath);
                }

                break;
            default:
                await using (DatabaseSession other = await _context.OpenSessionAsync())
                {
                    await other.ExecuteAsync(
                        "SELECT pg_advisory_lock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));
                    Assert.Equal(StorageMaintenanceOutcome.Skipped, (await RunOnceAsync(host, 1)).Outcome);
                    // PostgreSQL can end the session, and so release the lock, only after the client closed it.
                    await other.ExecuteAsync(
                        "SELECT pg_advisory_unlock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));
                }

                break;
        }

        StorageMaintenanceReport after = await RunOnceAsync(host, 1);

        Assert.Equal(
            continues ? before.Detected(StorageFinding.RecentEntry) + FilesPerPartition : 0,
            after.Detected(StorageFinding.RecentEntry));
        Assert.Equal(
            Partitions * FilesPerPartition,
            (await RunCheckAsync(host, 1))[^1].Detected(StorageFinding.RecentEntry));
    }

    // The host stands for another process: it has its own state, and the first one does not notice it.
    [Fact]
    public async Task ARunOfAnotherProcessInBetween_IsHarmless()
    {
        string[] files = CreateFilesInEachPartition(StorageArea.Quarantine, Old);
        using WebApplicationFactory<Program> host = CreateHost();
        StorageMaintenanceReport run;
        do
        {
            run = await RunOnceAsync(host, files.Length);
        }
        while (run.TotalResolved == 0);

        Assert.Equal(files.Length - 1, (await _context.EnforceAsync()).TotalResolved);
        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, files.Length);

        Assert.Equal(1, runs[^1].TotalResolved);
        Assert.Equal(files.Length, (await _context.LoadAuditsAsync()).Count);
    }

    // The restore and upgrade guides and scripts/lib/stack-test.sh search the log for these lines.
    [Fact]
    public async Task OnlyACompleteCheck_LogsThatItCompletedWithoutFindings()
    {
        using WebApplicationFactory<Program> host = CreateHost();

        List<StorageMaintenanceReport> runs = await RunCheckAsync(host, 1, StorageMaintenanceMode.ReportOnly);

        Assert.True(runs.Count > 1);
        Assert.All(runs.SkipLast(1), run =>
        {
            string[] lines = LinesOf(run);
            Assert.Contains(lines, line => line.Contains(" ended incomplete after ", StringComparison.Ordinal));
            Assert.All(lines, line => Assert.DoesNotContain("completed", line, StringComparison.Ordinal));
            Assert.All(lines, line => Assert.DoesNotContain("Findings=", line, StringComparison.Ordinal));
        });
        Assert.Matches(CompletedPattern(), string.Join('\n', LinesOf(runs[^1])));

        string[] LinesOf(StorageMaintenanceReport run) =>
            [.. factory.LogMessages.Where(message => message.Contains(run.CorrelationId, StringComparison.Ordinal))];
    }

    // The same expression as in scripts/lib/stack-test.sh.
    [GeneratedRegex(
        @"run ([0-9a-f]+) started in ReportOnly mode\..*run \1 completed in [0-9]+ ms: [^=]* Findings=none",
        RegexOptions.Singleline)]
    private static partial Regex CompletedPattern();

    private static void OneMinute(StorageMaintenanceOptions options) => options.MaximumRunMinutes = 1;

    private static void AssertAtMostOneRemovalPerRun(List<StorageMaintenanceReport> runs) =>
        Assert.All(runs.Zip(runs.Skip(1)), pair => Assert.InRange(
            pair.Second.TotalResolved - pair.First.TotalResolved, 0, 1));

    // By default 48 files in 16 parts.
    private WebApplicationFactory<Program> CreateHost(
        int entriesPerPartition = FilesPerPartition,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(new StorageMaintenanceState(entriesPerPartition));
            services.ConfigureDbContext<FileSentryDbContext>(options => options.AddInterceptors(interceptors));
        }));

    private Task<StorageMaintenanceReport> RunOnceAsync(
        WebApplicationFactory<Program> host,
        int maximumActions,
        StorageMaintenanceMode mode = StorageMaintenanceMode.Enforce,
        Action<StorageMaintenanceOptions>? configure = null) =>
        _context.RunAsync(mode, options =>
        {
            OneMinute(options);
            options.MaximumActionsPerPass = maximumActions;
            configure?.Invoke(options);
        }, host.Services);

    // Runs until the current check is complete.
    private async Task<List<StorageMaintenanceReport>> RunCheckAsync(
        WebApplicationFactory<Program> host,
        int maximumActions,
        StorageMaintenanceMode mode = StorageMaintenanceMode.Enforce,
        Action<StorageMaintenanceOptions>? configure = null)
    {
        var reports = new List<StorageMaintenanceReport>();
        do
        {
            Assert.True(reports.Count < 2000, "The check does not end.");
            reports.Add(await RunOnceAsync(host, maximumActions, mode, configure));
        }
        while (reports[^1].Outcome == StorageMaintenanceOutcome.Incomplete);

        Assert.Equal(StorageMaintenanceOutcome.Complete, reports[^1].Outcome);
        return reports;
    }

    private string CreateOrphan(char firstDigit) => WriteFile(
        _context.QuarantinePath(Guid.ParseExact(firstDigit + Guid.NewGuid().ToString("N")[1..], "N")), 4, Old);

    private string[] CreateFilesInEachPartition(StorageArea area, TimeSpan age) =>
        [.. Enumerable.Range(0, Partitions * FilesPerPartition).Select(index =>
        {
            string name = (index % Partitions).ToString("x", CultureInfo.InvariantCulture)
                + Guid.NewGuid().ToString("N")[1..];
            Guid id = Guid.ParseExact(name, "N");
            return WriteFile(
                area == StorageArea.Quarantine ? _context.QuarantinePath(id) : _context.CleanPath(id), 4, age);
        })];
}
