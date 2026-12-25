using System.Net;
using System.Net.Http.Json;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Security;
using FileSentry.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageRetentionTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private static readonly Action<StorageMaintenanceOptions> FailedScanRetention =
        options => options.ScanFailedRetentionDays = 1;

    private static readonly Action<StorageMaintenanceOptions> DeletedRecordRetention =
        options => options.DeletedRecordRetentionDays = 1;

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    // ------------------------------------------------------------------ temp files

    [Fact]
    public async Task TempRetention_RemovesOnlyExpiredGeneratedFiles_OldestFirstWithinTheLimit()
    {
        string oldest = WriteFile(_context.NewTempPath(), 4, TimeSpan.FromHours(5));
        string older = WriteFile(_context.NewTempPath(), 4, TimeSpan.FromHours(3));
        string recent = WriteFile(_context.NewTempPath(), 4, TimeSpan.FromMinutes(1));
        string future = WriteFile(_context.NewTempPath(), 4);
        File.SetLastWriteTimeUtc(future, DateTime.UtcNow.AddDays(2));
        string foreign = WriteFile(Path.Combine(factory.TempRootPath, "upload.tmp"), 4, Old);

        StorageMaintenanceReport first = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 1);

        Assert.Equal(2, first.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, first.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, first.Detected(StorageFinding.RecentEntry));
        Assert.Equal(1, first.Detected(StorageFinding.FutureTimestamp));
        Assert.Equal(1, first.Detected(StorageFinding.UnexpectedEntry));
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(older));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            "found 2 expired temp files; 1 were checked in this run",
            StringComparison.Ordinal));

        StorageMaintenanceReport second = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 1);
        Assert.Equal(1, second.Resolved(StorageFinding.ExpiredTempFile));
        Assert.False(File.Exists(older));

        StorageMaintenanceReport third = await _context.EnforceAsync();
        Assert.Equal(0, third.TotalResolved);
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(future));
        Assert.True(File.Exists(foreign));
        // Temp files are never charged or audited.
        Assert.Empty(await _context.LoadAuditsAsync());
    }

    [Fact]
    public async Task TempRetention_LockedFilesBeyondTheLimit_DoNotDelayNewerFiles()
    {
        // Leases without a registration, as held by uploads of another process.
        string[] locked = [.. Enumerable.Range(0, 5).Select(index =>
            WriteFile(_context.NewTempPath(), 4, TimeSpan.FromHours(10 - index)))];
        string[] newer = [.. Enumerable.Range(0, 3).Select(index =>
            WriteFile(_context.NewTempPath(), 4, TimeSpan.FromHours(5 - index)))];
        List<FileStream> leases = [.. locked.Select(path =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))];
        try
        {
            StorageMaintenanceReport first = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 2);

            Assert.Equal(2, first.Resolved(StorageFinding.ExpiredTempFile));
            Assert.Equal(locked.Length, first.Detected(StorageFinding.InFlightEntry));
            Assert.Equal([false, false, true], newer.Select(File.Exists));

            StorageMaintenanceReport second = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 2);

            Assert.Equal(1, second.Resolved(StorageFinding.ExpiredTempFile));
            Assert.All(newer, path => Assert.False(File.Exists(path)));
            Assert.All(locked, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            leases.ForEach(lease => lease.Dispose());
        }

        StorageMaintenanceReport released = await _context.EnforceAsync();
        Assert.Equal(locked.Length, released.Resolved(StorageFinding.ExpiredTempFile));
    }

    [Fact]
    public async Task TempRetention_ReportOnly_ProbesButChangesNothing()
    {
        string expired = WriteFile(_context.NewTempPath(), 4, Old);
        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport report = await _context.ReportAsync();

        Assert.Equal(1, report.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(0, report.TotalResolved);
        Assert.True(File.Exists(expired));
        Assert.Equal(before, await _context.SnapshotAsync());
    }

    // ------------------------------------------------------------------ failed scans

    [Fact]
    public async Task FailedScanRetention_DeletesOnlyTerminalExpiredFailures_ReleasingExactlyTheirSize()
    {
        // The service identity owns the records so the SDK can observe them.
        Guid ownerId = factory.ServiceId;
        DateTimeOffset expiredAt = DateTimeOffset.UtcNow.AddDays(-2);
        FileRecord terminal = FailedScan(ownerId, 100, expiredAt);
        FileRecord retryable = FailedScan(ownerId, 200, expiredAt);
        retryable.NextScanAttemptAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        FileRecord recent = FailedScan(ownerId, 400, DateTimeOffset.UtcNow.AddHours(-1));
        FileRecord clean = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 800, expiredAt);
        await _context.InsertAsync(terminal, retryable, recent, clean);
        WriteFile(_context.QuarantinePath(terminal.Id), 100, Old);
        // A stray copy from an interrupted promotion must be removed too.
        WriteFile(_context.CleanPath(terminal.Id), 100, Old);
        WriteFile(_context.QuarantinePath(retryable.Id), 200, Old);
        WriteFile(_context.QuarantinePath(recent.Id), 400, Old);
        WriteFile(_context.CleanPath(clean.Id), 800, Old);
        Assert.Equal(1500, await _context.GetChargedBytesAsync(ownerId));

        StorageMaintenanceReport disabled = await _context.EnforceAsync();
        Assert.Equal(0, disabled.Detected(StorageFinding.ExpiredFailedScan));
        string before = await _context.SnapshotAsync();
        StorageMaintenanceReport reportOnly = await _context.ReportAsync(FailedScanRetention);
        Assert.Equal(1, reportOnly.Detected(StorageFinding.ExpiredFailedScan));
        Assert.Equal(0, reportOnly.TotalResolved);
        Assert.Equal(before, await _context.SnapshotAsync());

        StorageMaintenanceReport enforce = await _context.EnforceAsync(FailedScanRetention);

        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, enforce.TotalResolved);
        FileRecord deleted = (await _context.LoadRecordAsync(terminal.Id))!;
        Assert.Equal(FileRecordStatus.Deleted, deleted.Status);
        Assert.Equal(FileStorageState.Deleted, deleted.StorageState);
        Assert.Null(deleted.NextScanAttemptAtUtc);
        Assert.False(File.Exists(_context.QuarantinePath(terminal.Id)));
        Assert.False(File.Exists(_context.CleanPath(terminal.Id)));
        AuditEvent audit = Assert.Single(await _context.LoadAuditsAsync(terminal.Id));
        Assert.Equal(AuditEventType.FailedScanRetentionDeleted, audit.EventType);
        Assert.Equal(FileRecordStatus.ScanFailed, audit.PreviousStatus);
        Assert.Equal(FileRecordStatus.Deleted, audit.NewStatus);
        Assert.Equal(ScanFailureCode.ScannerUnavailable, audit.FailureCode);
        Assert.Null(audit.ActorUserId);
        Assert.Equal(enforce.CorrelationId, audit.CorrelationId);
        Assert.Equal(1400, await _context.GetChargedBytesAsync(ownerId));
        foreach (FileRecord untouched in new[] { retryable, recent, clean })
        {
            Assert.Equal(untouched.Status, (await _context.LoadRecordAsync(untouched.Id))!.Status);
        }

        await _context.AssertNoUnchargedRetainedBytesAsync();

        // Observable through the API and the SDK as the existing terminal "Deleted" status.
        using HttpClient httpClient = _context.CreateClient();
        using var sdk = new FileSentryClient(httpClient, new FileSentryClientOptions
        {
            BaseAddress = httpClient.BaseAddress!,
            ApiKey = factory.ServiceApiKey
        });
        FileMetadata metadata = await sdk.GetFileAsync(terminal.Id);
        Assert.Equal(FileStatus.Deleted, metadata.Status);
        FileSentryApiException download = await Assert.ThrowsAsync<FileSentryApiException>(() =>
            sdk.DownloadAsync(terminal.Id));
        Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
        Assert.Equal("FILE_NOT_CLEAN", download.Code);
        await sdk.DeleteAsync(terminal.Id);
        Assert.Equal(1400, await _context.GetChargedBytesAsync(ownerId));

        StorageMaintenanceReport again = await _context.EnforceAsync(FailedScanRetention);
        Assert.Equal(0, again.TotalResolved);
    }

    [Fact]
    public async Task FailedScanRetention_WithAlreadyMissingBytes_KeepsTheRecordCharged()
    {
        // Absent bytes are indistinguishable from bytes on an unmounted or replaced volume, so
        // retention never releases a charge it did not observe and remove itself. This also
        // covers a crash after a previous run removed the bytes but before it committed: the
        // record stays charged (fail-safe) until the owner deletes it.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord missing = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(missing);

        for (int run = 0; run < 2; run++)
        {
            StorageMaintenanceReport report = await _context.EnforceAsync(FailedScanRetention);

            Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
            Assert.True(report.Detected(StorageFinding.MissingBytes) >= 1);
            Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(missing.Id))!.Status);
            Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
            Assert.Empty(await _context.LoadAuditsAsync(missing.Id));
        }

        using HttpClient client = _context.CreateClient();
        HttpResponseMessage delete = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{missing.Id}", ownerId);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedScanRetention_WithMissingOrReplacedQuarantineRoot_ReleasesNothing(
        bool replaceWithEmptyDirectory)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        WriteFile(_context.QuarantinePath(failed.Id), 64, Old);
        string root = factory.QuarantineRootPath;
        string away = root + "-unmounted";
        StorageMaintenanceReport report;

        Directory.Move(root, away);
        try
        {
            if (replaceWithEmptyDirectory)
            {
                // An empty volume mounted in place of the real one passes root verification.
                Directory.CreateDirectory(root);
            }

            report = await _context.EnforceAsync(FailedScanRetention);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            Directory.Move(away, root);
        }

        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
        Assert.Empty(await _context.LoadAuditsAsync(failed.Id));
        Assert.True(File.Exists(_context.QuarantinePath(failed.Id)));

        // Once the real storage is back, retention observes and removes the bytes.
        StorageMaintenanceReport restored = await _context.EnforceAsync(FailedScanRetention);
        Assert.Equal(1, restored.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.False(File.Exists(_context.QuarantinePath(failed.Id)));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task FailedScanRetention_WithEmptyReplacementRootBesideADuplicate_ReleasesNothing()
    {
        // An interrupted promotion left a matching clean duplicate; the quarantine volume is
        // then replaced by an empty one. The duplicate must not stand in for the real bytes.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        WriteFile(_context.QuarantinePath(failed.Id), 64, Old);
        string duplicate = WriteFile(_context.CleanPath(failed.Id), 64, Old);
        string root = factory.QuarantineRootPath;
        string away = root + "-unmounted";
        StorageMaintenanceReport report;

        Directory.Move(root, away);
        Directory.CreateDirectory(root);
        try
        {
            report = await _context.EnforceAsync(FailedScanRetention);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Move(away, root);
        }

        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.True(File.Exists(duplicate));
        Assert.True(File.Exists(_context.QuarantinePath(failed.Id)));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
        Assert.Empty(await _context.LoadAuditsAsync(failed.Id));
    }

    [Fact]
    public async Task FailedScanRetention_UnprocessableOldestRecords_DoNotStarveNewerOnes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        // The oldest records can never be released: their bytes are missing.
        FileRecord missingOldest = FailedScan(ownerId, 16, DateTimeOffset.UtcNow.AddDays(-9));
        FileRecord missingOlder = FailedScan(ownerId, 16, DateTimeOffset.UtcNow.AddDays(-8));
        FileRecord removable = FailedScan(ownerId, 16, DateTimeOffset.UtcNow.AddDays(-2));
        await _context.InsertAsync(missingOldest, missingOlder, removable);
        WriteFile(_context.QuarantinePath(removable.Id), 16, Old);

        StorageMaintenanceReport report = await _context.EnforceAsync(options =>
        {
            options.ScanFailedRetentionDays = 1;
            options.MaximumActionsPerPass = 1;
        });

        Assert.Equal(1, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(removable.Id))!.Status);
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(missingOldest.Id))!.Status);
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(missingOlder.Id))!.Status);
        Assert.Equal(32, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task FailedScanRetention_WithSameSizeForeignContent_ReleasesNothing()
    {
        // A file of the recorded size but different content is not the record's bytes.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        string foreign = _context.QuarantinePath(failed.Id);
        File.WriteAllBytes(foreign, Enumerable.Repeat((byte)7, 64).ToArray());
        SetAge(foreign, Old);

        StorageMaintenanceReport report = await _context.EnforceAsync(FailedScanRetention);

        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, report.Detected(StorageFinding.ContentMismatch));
        Assert.True(File.Exists(foreign));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
    }

    [Theory]
    [InlineData(FileStorageState.Quarantine)]
    [InlineData(FileStorageState.Clean)]
    public async Task FailedScanRetention_RemovesTheOtherCopyFirst_SoAFailureKeepsTheRecordsOwnCopy(
        FileStorageState state)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord[] records = SeedDuplicatedFailedScans(ownerId, state);
        await _context.InsertAsync(records);
        WriteBothCopies(records);
        string otherRoot = state == FileStorageState.Clean
            ? factory.QuarantineRootPath
            : factory.CleanRootPath;

        StorageMaintenanceReport report;
        SetDirectoryMode(otherRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            report = await _context.EnforceAsync(options =>
            {
                options.ScanFailedRetentionDays = 1;
                options.MaximumActionsPerPass = 1;
            });
        }
        finally
        {
            RestoreDirectoryMode(otherRoot);
        }

        // The duplicate in the other area could not be removed, so no record's own copy was
        // touched.
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.All(records, record => Assert.True(File.Exists(_context.QuarantinePath(record.Id))));
        Assert.All(records, record => Assert.True(File.Exists(_context.CleanPath(record.Id))));
        Assert.Equal(96, await _context.GetChargedBytesAsync(ownerId));
    }

    [Theory]
    [InlineData(FileStorageState.Quarantine)]
    [InlineData(FileStorageState.Clean)]
    public async Task FailedScanRetention_PartialRemovals_CountAgainstTheActionLimit(FileStorageState state)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord[] records = SeedDuplicatedFailedScans(ownerId, state);
        await _context.InsertAsync(records);
        WriteBothCopies(records);
        (string ownRoot, Func<Guid, string> otherPath, Func<Guid, string> ownPath) =
            state == FileStorageState.Clean
                ? (factory.CleanRootPath, (Func<Guid, string>)_context.QuarantinePath, (Func<Guid, string>)_context.CleanPath)
                : (factory.QuarantineRootPath, _context.CleanPath, _context.QuarantinePath);

        StorageMaintenanceReport report;
        SetDirectoryMode(ownRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            report = await _context.EnforceAsync(options =>
            {
                options.ScanFailedRetentionDays = 1;
                options.MaximumActionsPerPass = 1;
            });
        }
        finally
        {
            RestoreDirectoryMode(ownRoot);
        }

        // Only the oldest record was attempted: its duplicate in the other area went first,
        // then its own copy could not be removed. The other records' bytes were not touched.
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.False(File.Exists(otherPath(records[0].Id)));
        Assert.True(File.Exists(otherPath(records[1].Id)));
        Assert.True(File.Exists(otherPath(records[2].Id)));
        Assert.All(records, record => Assert.True(File.Exists(ownPath(record.Id))));
        Assert.Equal(96, await _context.GetChargedBytesAsync(ownerId));
    }

    private static FileRecord[] SeedDuplicatedFailedScans(Guid ownerId, FileStorageState state) =>
        Enumerable.Range(0, 3)
            .Select(index =>
            {
                FileRecord record = FailedScan(ownerId, 32, DateTimeOffset.UtcNow.AddDays(-5 + index));
                record.StorageState = state;
                return record;
            })
            .ToArray();

    private void WriteBothCopies(IEnumerable<FileRecord> records)
    {
        foreach (FileRecord record in records)
        {
            WriteFile(_context.QuarantinePath(record.Id), 32, Old);
            WriteFile(_context.CleanPath(record.Id), 32, Old);
        }
    }

    [Fact]
    public async Task FailedScanRetention_StopsWhenTheCursorCannotAdvance()
    {
        // A finite 0001-01-01 timestamp reads back as DateTimeOffset.MinValue, which Npgsql
        // writes as -infinity, so a full page of such rows would otherwise repeat forever.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord[] records = Enumerable.Range(0, 501)
            .Select(_ => FailedScan(ownerId, 8, DateTimeOffset.UtcNow.AddDays(-3)))
            .ToArray();
        await _context.InsertAsync(records);
        await using (DatabaseSession session = await _context.OpenSessionAsync())
        {
            await session.ExecuteAsync(
                """UPDATE "FileRecords" SET "ScanCompletedAtUtc" = TIMESTAMPTZ '0001-01-01 00:00:00+00' WHERE "OwnerId" = @owner""",
                ("owner", ownerId));
        }

        Task<StorageMaintenanceReport> run = _context.EnforceAsync(FailedScanRetention);
        Task completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60)));

        Assert.Same(run, completed);
        StorageMaintenanceReport report = await run;
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Failed-scan retention stopped because its keyset cursor did not advance.",
            StringComparison.Ordinal));
        Assert.Equal(StorageMaintenanceOutcome.Incomplete, report.Outcome);
        Assert.DoesNotContain(factory.LogMessages, message =>
            message.Contains($"{report.CorrelationId} completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedScanRetention_StopsWhenMixedSentinelTimestampsWouldAlternatePages()
    {
        // -infinity rows with high ids sort before finite 0001-01-01 rows with low ids, and
        // both read back as DateTimeOffset.MinValue, so the cursor would alternate between two
        // full pages without ever repeating one.
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord[] records = Enumerable.Range(0, 1000)
            .Select(index =>
            {
                FileRecord record = FailedScan(ownerId, 8, DateTimeOffset.UtcNow.AddDays(-3));
                Span<byte> id = stackalloc byte[16];
                Guid.NewGuid().TryWriteBytes(id, bigEndian: true, out _);
                id[0] = index < 500 ? (byte)0xF0 : (byte)0x10;
                record.Id = new Guid(id, bigEndian: true);
                return record;
            })
            .ToArray();
        await _context.InsertAsync(records);
        await using (DatabaseSession session = await _context.OpenSessionAsync())
        {
            await session.ExecuteAsync(
                """
                UPDATE "FileRecords"
                SET "ScanCompletedAtUtc" = CASE WHEN "Id" >= '80000000-0000-0000-0000-000000000000'::uuid
                    THEN TIMESTAMPTZ '-infinity'
                    ELSE TIMESTAMPTZ '0001-01-01 00:00:00+00' END
                WHERE "OwnerId" = @owner
                """,
                ("owner", ownerId));
        }

        Task<StorageMaintenanceReport> run = _context.EnforceAsync(FailedScanRetention);
        Task completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60)));

        Assert.Same(run, completed);
        StorageMaintenanceReport report = await run;
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Failed-scan retention stopped because its keyset cursor did not advance.",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedScanRetention_WithSymlinkedRoot_TouchesNothing()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        WriteFile(_context.QuarantinePath(failed.Id), 64, Old);
        string root = factory.QuarantineRootPath;
        string target = Path.Combine(_context.OutsideRootPath, "relocated-quarantine");
        StorageMaintenanceReport report;

        Directory.Move(root, target);
        Directory.CreateSymbolicLink(root, target);
        try
        {
            report = await _context.EnforceAsync(FailedScanRetention);
        }
        finally
        {
            Directory.Delete(root);
            Directory.Move(target, root);
        }

        Assert.True(report.Detected(StorageFinding.UnverifiableRoot) >= 1);
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.True(File.Exists(_context.QuarantinePath(failed.Id)));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task FailedScanRetention_WithLinkAtTheRecordPath_KeepsTheLinkAndItsTarget()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        string outsideFile = WriteFile(Path.Combine(_context.OutsideRootPath, "victim.bin"), 64, Old);
        File.CreateSymbolicLink(_context.QuarantinePath(failed.Id), outsideFile);

        StorageMaintenanceReport report = await _context.EnforceAsync(FailedScanRetention);

        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.True(report.Detected(StorageFinding.UnverifiableEntry) >= 1);
        Assert.NotNull(new FileInfo(_context.QuarantinePath(failed.Id)).LinkTarget);
        Assert.True(File.Exists(outsideFile));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
    }

    // The same if the area disappears directly after the check of the storage identity.
    [Fact]
    public async Task OwnerDelete_WithAStorageRootThatDisappearsAfterTheCheck_FailsClosedAndStaysCharged()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord pending = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 32);
        await _context.InsertAsync(pending);
        WriteFile(_context.QuarantinePath(pending.Id), 32, Old);
        string root = factory.QuarantineRootPath;
        string away = root + "-unmounted";
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        using HttpClient client = _context.CreateClient(host);
        gate().AfterCheck = () => Directory.Move(root, away);
        HttpResponseMessage delete;
        try
        {
            delete = await _context.SendAsync(
                client, HttpMethod.Delete, $"/api/v1/files/{pending.Id}", ownerId);
        }
        finally
        {
            gate().AfterCheck = null;
            Directory.Move(away, root);
        }

        Assert.Equal(HttpStatusCode.InternalServerError, delete.StatusCode);
        Assert.Equal(FileRecordStatus.PendingScan, (await _context.LoadRecordAsync(pending.Id))!.Status);
        Assert.Equal(32, await _context.GetChargedBytesAsync(ownerId));
        Assert.True(File.Exists(_context.QuarantinePath(pending.Id)));
    }

    [Fact]
    public async Task OwnerDelete_WithMissingStorageRoot_FailsClosedAndStaysCharged()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord pending = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 32);
        await _context.InsertAsync(pending);
        WriteFile(_context.QuarantinePath(pending.Id), 32, Old);
        string root = factory.QuarantineRootPath;
        string away = root + "-unmounted";
        HttpResponseMessage delete;

        using HttpClient client = _context.CreateClient();
        Directory.Move(root, away);
        try
        {
            delete = await _context.SendAsync(
                client, HttpMethod.Delete, $"/api/v1/files/{pending.Id}", ownerId);
        }
        finally
        {
            Directory.Move(away, root);
        }

        // A missing directory proves nothing about where the bytes are.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, delete.StatusCode);
        Assert.Equal(StorageIdentityGate.ErrorCode, await ReadProblemCodeAsync(delete));
        Assert.Equal(FileRecordStatus.PendingScan, (await _context.LoadRecordAsync(pending.Id))!.Status);
        Assert.Equal(32, await _context.GetChargedBytesAsync(ownerId));
        Assert.True(File.Exists(_context.QuarantinePath(pending.Id)));
        Assert.DoesNotContain(factory.LoggedExceptions, entry =>
            entry.Category.EndsWith(".FileAccessService", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedScanRetention_WithUndeletableBytes_KeepsTheRecordCharged()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 64, DateTimeOffset.UtcNow.AddDays(-3));
        await _context.InsertAsync(failed);
        string bytes = WriteFile(_context.QuarantinePath(failed.Id), 64, Old);
        StorageMaintenanceReport report;

        SetDirectoryMode(factory.QuarantineRootPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            report = await _context.EnforceAsync(FailedScanRetention);
        }
        finally
        {
            RestoreDirectoryMode(factory.QuarantineRootPath);
        }

        Assert.Equal(1, report.Detected(StorageFinding.ExpiredFailedScan));
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableEntry));
        Assert.True(File.Exists(bytes));
        FileRecord after = (await _context.LoadRecordAsync(failed.Id))!;
        Assert.Equal(FileRecordStatus.ScanFailed, after.Status);
        Assert.Equal(FileStorageState.Quarantine, after.StorageState);
        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
        Assert.Empty(await _context.LoadAuditsAsync());
        _context.AssertLogsContainNo();
    }

    [Fact]
    public async Task FailedScanRetention_IsThrottledOldestFirst_AndSkipsLockedRows()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord oldest = FailedScan(ownerId, 8, DateTimeOffset.UtcNow.AddDays(-9));
        FileRecord older = FailedScan(ownerId, 8, DateTimeOffset.UtcNow.AddDays(-5));
        await _context.InsertAsync(oldest, older);
        // Retained bytes keep the records pass consistent, so RecordBusy comes from retention.
        WriteFile(_context.QuarantinePath(oldest.Id), 8, Old);
        WriteFile(_context.QuarantinePath(older.Id), 8, Old);

        StorageMaintenanceReport throttled = await _context.EnforceAsync(options =>
        {
            options.ScanFailedRetentionDays = 1;
            options.MaximumActionsPerPass = 1;
        });

        Assert.Equal(1, throttled.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(oldest.Id))!.Status);
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(older.Id))!.Status);

        await using (DatabaseSession owner = await _context.OpenSessionAsync())
        {
            await owner.BeginAsync();
            await owner.ExecuteAsync("""SELECT 1 FROM "FileRecords" WHERE "Id" = @id FOR UPDATE""", ("id", older.Id));

            StorageMaintenanceReport locked = await _context.EnforceAsync(FailedScanRetention);

            Assert.Equal(1, locked.Detected(StorageFinding.RecordBusy));
            Assert.Equal(0, locked.TotalResolved);
            Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(older.Id))!.Status);
        }

        StorageMaintenanceReport released = await _context.EnforceAsync(FailedScanRetention);
        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
    }

    // ------------------------------------------------------------------ deleted-record purge

    [Fact]
    public async Task Purge_RemovesOldDeletedRecords_KeepsAuditTrailAndInfectedEvidence()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-30);
        FileRecord purgeable = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8, old);
        FileRecord infectedHistory = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8, old);
        FileRecord infectedRemoved = NewRecord(ownerId, FileRecordStatus.Infected, FileStorageState.Deleted, 8, old);
        FileRecord recentlyDeleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        FileRecord oldClean = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8, old);
        await _context.InsertAsync(
            purgeable,
            infectedHistory,
            infectedRemoved,
            recentlyDeleted,
            oldClean,
            Attempt(purgeable.Id, ScanAttemptResult.Clean, old),
            Attempt(infectedHistory.Id, ScanAttemptResult.Clean, old),
            Attempt(infectedHistory.Id, ScanAttemptResult.Infected, old, attemptNumber: 2),
            Attempt(infectedRemoved.Id, ScanAttemptResult.Infected, old),
            PriorAudit(purgeable.Id, ownerId, old));
        WriteFile(_context.CleanPath(oldClean.Id), 8, Old);
        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport reportOnly = await _context.ReportAsync(DeletedRecordRetention);
        Assert.Equal(1, reportOnly.Detected(StorageFinding.ExpiredDeletedRecord));
        Assert.Equal(before, await _context.SnapshotAsync());
        StorageMaintenanceReport disabled = await _context.EnforceAsync();
        Assert.Equal(0, disabled.Detected(StorageFinding.ExpiredDeletedRecord));

        StorageMaintenanceReport enforce = await _context.EnforceAsync(DeletedRecordRetention);

        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredDeletedRecord));
        Assert.Null(await _context.LoadRecordAsync(purgeable.Id));
        Assert.Equal(0, await _context.CountScanAttemptsAsync(purgeable.Id));
        List<AuditEvent> trail = await _context.LoadAuditsAsync(purgeable.Id);
        Assert.Equal(
            [AuditEventType.FileDeleted, AuditEventType.DeletedRecordPurged],
            trail.Select(auditEvent => auditEvent.EventType));
        AuditEvent purge = trail[1];
        Assert.Equal(FileRecordStatus.Deleted, purge.PreviousStatus);
        Assert.Null(purge.NewStatus);
        Assert.Null(purge.ActorUserId);
        foreach (FileRecord kept in new[] { infectedHistory, infectedRemoved, recentlyDeleted, oldClean })
        {
            Assert.NotNull(await _context.LoadRecordAsync(kept.Id));
        }

        Assert.Equal(2, await _context.CountScanAttemptsAsync(infectedHistory.Id));
        Assert.Equal(8, await _context.GetChargedBytesAsync(ownerId));

        // A purged record looks exactly like an identifier that never existed.
        using HttpClient client = _context.CreateClient();
        HttpResponseMessage metadata = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{purgeable.Id}", ownerId);
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
        Assert.Equal("FILE_NOT_FOUND", await ReadProblemCodeAsync(metadata));
        HttpResponseMessage delete = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{purgeable.Id}", ownerId);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        HttpResponseMessage list = await _context.SendAsync(client, HttpMethod.Get, "/api/v1/files", ownerId);
        List<FileMetadataResponse> files = (await list.Content.ReadFromJsonAsync<List<FileMetadataResponse>>())!;
        Assert.DoesNotContain(files, file => file.FileId == purgeable.Id);
        Assert.Contains(files, file => file.FileId == infectedHistory.Id && file.Status == "Deleted");

        Assert.Equal(0, (await _context.EnforceAsync(DeletedRecordRetention)).TotalResolved);
    }

    [Fact]
    public async Task FailedScanDeletedInARun_IsNotPurgedInTheSameRun()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord failed = FailedScan(ownerId, 8, DateTimeOffset.UtcNow.AddDays(-30));
        await _context.InsertAsync(failed);
        // Retention releases only bytes it observes and removes itself.
        WriteFile(_context.QuarantinePath(failed.Id), 8, Old);

        StorageMaintenanceReport report = await _context.EnforceAsync(options =>
        {
            options.ScanFailedRetentionDays = 1;
            options.DeletedRecordRetentionDays = 1;
        });

        Assert.Equal(1, report.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(0, report.Detected(StorageFinding.ExpiredDeletedRecord));
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(failed.Id))!.Status);
    }

    private static FileRecord FailedScan(Guid ownerId, long sizeBytes, DateTimeOffset completedAt)
    {
        FileRecord record = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, sizeBytes, completedAt);
        record.ScanCompletedAtUtc = completedAt;
        record.ScanAttemptCount = 3;
        record.LastScanFailureCode = ScanFailureCode.ScannerUnavailable;
        return record;
    }

    private static ScanAttempt Attempt(
        Guid fileId,
        ScanAttemptResult result,
        DateTimeOffset at,
        int attemptNumber = 1) => new()
        {
            Id = Guid.NewGuid(),
            FileRecordId = fileId,
            AttemptNumber = attemptNumber,
            StartedAtUtc = at,
            CompletedAtUtc = at,
            Result = result,
            DetectionName = result == ScanAttemptResult.Infected ? "Test-Signature" : null
        };

    private static AuditEvent PriorAudit(Guid fileId, Guid ownerId, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(),
        ActorUserId = ownerId,
        FileRecordId = fileId,
        EventType = AuditEventType.FileDeleted,
        OccurredAtUtc = at,
        CorrelationId = Guid.NewGuid().ToString("N"),
        PreviousStatus = FileRecordStatus.Clean,
        NewStatus = FileRecordStatus.Deleted
    };
}
