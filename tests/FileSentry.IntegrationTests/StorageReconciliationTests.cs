using System.Net;
using System.Net.Http.Json;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageReconciliationTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    // ------------------------------------------------------------------ crash recovery

    [Fact]
    public async Task OrphansFromCrashBeforeCommit_AreReportedThenRemovedWithAudit_WithoutQuotaChange()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord charged = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 64);
        await _context.InsertAsync(charged);
        WriteFile(_context.QuarantinePath(charged.Id), 64, Old);
        Guid quarantineOrphan = Guid.NewGuid();
        Guid cleanOrphan = Guid.NewGuid();
        WriteFile(_context.QuarantinePath(quarantineOrphan), 10, Old);
        WriteFile(_context.CleanPath(cleanOrphan), 20, Old);
        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport reportOnly = await _context.ReportAsync();

        Assert.Equal(2, reportOnly.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, reportOnly.TotalResolved);
        Assert.Equal(before, await _context.SnapshotAsync());

        StorageMaintenanceReport enforce = await _context.EnforceAsync();

        Assert.Equal(2, enforce.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(2, enforce.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(_context.QuarantinePath(quarantineOrphan)));
        Assert.False(File.Exists(_context.CleanPath(cleanOrphan)));
        Assert.True(File.Exists(_context.QuarantinePath(charged.Id)));
        foreach (Guid orphanId in new[] { quarantineOrphan, cleanOrphan })
        {
            AuditEvent removal = Assert.Single(await _context.LoadAuditsAsync(orphanId));
            Assert.Equal(AuditEventType.OrphanedStorageRemoved, removal.EventType);
            Assert.Null(removal.ActorUserId);
            Assert.Null(removal.PreviousStatus);
            Assert.Null(removal.NewStatus);
            Assert.Null(removal.FailureCode);
            Assert.Equal(enforce.CorrelationId, removal.CorrelationId);
        }

        Assert.Equal(64, await _context.GetChargedBytesAsync(ownerId));
        await _context.AssertNoUnchargedRetainedBytesAsync();
        StorageMaintenanceReport again = await _context.EnforceAsync();
        Assert.Equal(0, again.TotalResolved);
        Assert.Equal(0, again.Detected(StorageFinding.OrphanedFile));
        _context.AssertLogsContainNo();
    }

    [Fact]
    public async Task RecentAndFutureDatedOrphans_AreNeverRemoved()
    {
        Guid recentId = Guid.NewGuid();
        Guid futureId = Guid.NewGuid();
        Guid boundaryId = Guid.NewGuid();
        WriteFile(_context.QuarantinePath(recentId), 4, TimeSpan.FromMinutes(MinimumAgeMinutes - 2));
        string futurePath = WriteFile(_context.CleanPath(futureId), 4);
        File.SetLastWriteTimeUtc(futurePath, DateTime.UtcNow.AddDays(30));
        WriteFile(_context.QuarantinePath(boundaryId), 4, TimeSpan.FromMinutes(MinimumAgeMinutes + 1));

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(1, report.Detected(StorageFinding.RecentEntry));
        Assert.Equal(1, report.Detected(StorageFinding.FutureTimestamp));
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.True(File.Exists(_context.QuarantinePath(recentId)));
        Assert.True(File.Exists(futurePath));
        Assert.False(File.Exists(_context.QuarantinePath(boundaryId)));
        Assert.Empty(await _context.LoadAuditsAsync(recentId));
        Assert.Empty(await _context.LoadAuditsAsync(futureId));
    }

    [Fact]
    public async Task OrphanWhoseFileLockIsHeld_IsInFlight_ThenRemovedAfterRelease()
    {
        Guid fileId = Guid.NewGuid();
        string path = WriteFile(_context.QuarantinePath(fileId), 4, Old);
        await using DatabaseSession upload = await _context.OpenSessionAsync();
        await upload.BeginAsync();
        await upload.ExecuteAsync("SELECT pg_advisory_xact_lock(@key)", ("key", StorageLockKeys.GetFileKey(fileId)));

        StorageMaintenanceReport held = await _context.EnforceAsync();

        Assert.Equal(1, held.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(0, held.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, held.TotalResolved);
        Assert.True(File.Exists(path));

        await upload.RollbackAsync();
        StorageMaintenanceReport released = await _context.EnforceAsync();

        Assert.Equal(1, released.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task BytesOfDeletedRecords_AreRemovedWithAudit_AndQuotaStaysZero()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 32);
        await _context.InsertAsync(deleted);
        // A crash between an owner delete's byte removal and a retry, or a manual restore,
        // can leave bytes behind a record that is already uncharged.
        WriteFile(_context.QuarantinePath(deleted.Id), 32, Old);
        WriteFile(_context.CleanPath(deleted.Id), 32, Old);
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        FileRecord before = (await _context.LoadRecordAsync(deleted.Id))!;

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(2, report.Resolved(StorageFinding.DeletedRecordFile));
        Assert.False(File.Exists(_context.QuarantinePath(deleted.Id)));
        Assert.False(File.Exists(_context.CleanPath(deleted.Id)));
        List<AuditEvent> audits = await _context.LoadAuditsAsync(deleted.Id);
        Assert.Equal(2, audits.Count);
        Assert.All(audits, auditEvent =>
        {
            Assert.Equal(AuditEventType.OrphanedStorageRemoved, auditEvent.EventType);
            Assert.Equal(FileRecordStatus.Deleted, auditEvent.PreviousStatus);
            Assert.Equal(FileRecordStatus.Deleted, auditEvent.NewStatus);
        });
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        FileRecord after = (await _context.LoadRecordAsync(deleted.Id))!;
        Assert.Equal(before.UpdatedAtUtc, after.UpdatedAtUtc);
        Assert.Equal(0, (await _context.EnforceAsync()).TotalResolved);
    }

    // ------------------------------------------------------------------ record findings

    [Fact]
    public async Task MissingBytes_AreReportedOnly_AndApiBehaviourIsUnchanged()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        DateTimeOffset at = DateTimeOffset.UtcNow.AddDays(-1);
        FileRecord clean = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 40, at);
        FileRecord pending = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 50, at);
        await _context.InsertAsync(clean, pending);
        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(2, report.Detected(StorageFinding.MissingBytes));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(before, await _context.SnapshotAsync());
        Assert.Equal(90, await _context.GetChargedBytesAsync(ownerId));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Storage maintenance finding MissingBytes in Records for {clean.Id}",
            StringComparison.Ordinal));

        using HttpClient client = _context.CreateClient();
        HttpResponseMessage metadata = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{clean.Id}", ownerId);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        Assert.Equal("Clean", (await metadata.Content.ReadFromJsonAsync<FileMetadataResponse>())!.Status);
        HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{clean.Id}/download", ownerId);
        Assert.Equal(HttpStatusCode.InternalServerError, download.StatusCode);
        Assert.Equal("FILE_CONTENT_UNAVAILABLE", await ReadProblemCodeAsync(download));
        HttpResponseMessage pendingDownload = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{pending.Id}/download", ownerId);
        Assert.Equal(HttpStatusCode.Conflict, pendingDownload.StatusCode);
        Assert.Equal("FILE_NOT_CLEAN", await ReadProblemCodeAsync(pendingDownload));

        // Owner delete confirms absence and releases exactly the record's charge.
        HttpResponseMessage delete = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{clean.Id}", ownerId);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(50, await _context.GetChargedBytesAsync(ownerId));
        StorageMaintenanceReport afterDelete = await _context.EnforceAsync();
        Assert.Equal(1, afterDelete.Detected(StorageFinding.MissingBytes));
    }

    [Fact]
    public async Task CopyInconsistencies_AreReportedButNeverRepairedOrPromoted()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord duplicate = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 8);
        FileRecord misplaced = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 8);
        FileRecord unpromoted = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord sizeMismatch = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        await _context.InsertAsync(duplicate, misplaced, unpromoted, sizeMismatch);
        WriteFile(_context.QuarantinePath(duplicate.Id), 8, Old);
        WriteFile(_context.CleanPath(duplicate.Id), 8, Old);
        WriteFile(_context.CleanPath(misplaced.Id), 8, Old);
        WriteFile(_context.QuarantinePath(unpromoted.Id), 8, Old);
        WriteFile(_context.CleanPath(sizeMismatch.Id), 9, Old);
        long chargedBefore = await _context.GetChargedBytesAsync(ownerId);
        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(1, report.Detected(StorageFinding.DuplicateCopy));
        Assert.Equal(1, report.Detected(StorageFinding.MisplacedCopy));
        Assert.Equal(1, report.Detected(StorageFinding.UnpromotedCopy));
        Assert.Equal(1, report.Detected(StorageFinding.SizeMismatch));
        Assert.Equal(0, report.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(before, await _context.SnapshotAsync());
        Assert.Equal(chargedBefore, await _context.GetChargedBytesAsync(ownerId));

        // The unpromoted Clean record is still not downloadable from quarantine.
        using HttpClient client = _context.CreateClient();
        HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{unpromoted.Id}/download", ownerId);
        Assert.Equal(HttpStatusCode.InternalServerError, download.StatusCode);
        HttpResponseMessage oversized = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{sizeMismatch.Id}/download", ownerId);
        Assert.Equal(HttpStatusCode.InternalServerError, oversized.StatusCode);
    }

    // ------------------------------------------------------------------ concurrency

    [Fact]
    public async Task ScannerOwnedRecords_AreNeitherReportedNorTouched()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord pending = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 8);
        FileRecord infected = NewRecord(ownerId, FileRecordStatus.Infected, FileStorageState.Quarantine, 8);
        await _context.InsertAsync(pending, infected);
        // A promotion in progress: both copies exist while the worker owns the record.
        WriteFile(_context.QuarantinePath(pending.Id), 8, Old);
        WriteFile(_context.CleanPath(pending.Id), 8, Old);
        // Infected bytes awaiting the worker's cleanup.
        WriteFile(_context.QuarantinePath(infected.Id), 8, Old);
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            FileScanJob? job = await scope.ServiceProvider
                .GetRequiredService<FileScanWorkflowService>()
                .TryClaimNextAsync(default);
            Assert.Equal(pending.Id, job?.FileRecordId);
        }

        string before = await _context.SnapshotAsync();

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(0, report.Detected(StorageFinding.DuplicateCopy));
        Assert.Equal(0, report.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, report.Detected(StorageFinding.RecordBusy));
        Assert.Equal(before, await _context.SnapshotAsync());
        Assert.Equal(FileRecordStatus.Scanning, (await _context.LoadRecordAsync(pending.Id))!.Status);
    }

    [Fact]
    public async Task RecordLockedByAnotherTransaction_IsRecordBusy_ThenReportedAfterRelease()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord missing = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        await _context.InsertAsync(missing, deleted);
        string leftover = WriteFile(_context.QuarantinePath(deleted.Id), 8, Old);
        await using DatabaseSession owner = await _context.OpenSessionAsync();
        await owner.BeginAsync();
        await owner.ExecuteAsync(
            """SELECT 1 FROM "FileRecords" WHERE "Id" = ANY(@ids) FOR UPDATE""",
            ("ids", new[] { missing.Id, deleted.Id }));

        StorageMaintenanceReport locked = await _context.EnforceAsync();

        Assert.Equal(2, locked.Detected(StorageFinding.RecordBusy));
        Assert.Equal(0, locked.Detected(StorageFinding.MissingBytes));
        Assert.Equal(0, locked.TotalResolved);
        Assert.True(File.Exists(leftover));

        await owner.RollbackAsync();
        StorageMaintenanceReport released = await _context.EnforceAsync();

        Assert.Equal(0, released.Detected(StorageFinding.RecordBusy));
        Assert.Equal(1, released.Detected(StorageFinding.MissingBytes));
        Assert.Equal(1, released.Resolved(StorageFinding.DeletedRecordFile));
        Assert.False(File.Exists(leftover));
    }

    [Fact]
    public async Task OwnerDeleteInProgress_IsRecordBusy_AndCompletesWithQuotaReleased()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord record = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 24);
        await _context.InsertAsync(record);
        WriteFile(_context.CleanPath(record.Id), 24, Old);
        var pause = new CommitPauseInterceptor(AuditEventType.FileDeleted);
        using WebApplicationFactory<Program> deleteHost = _context.WithInterceptors(pause);
        using HttpClient client = _context.CreateClient(deleteHost);

        Task<HttpResponseMessage> delete = Task.Run(() => _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", ownerId));
        try
        {
            Assert.Equal(record.Id, await pause.Gate.WaitUntilReachedAsync());
            // The bytes are gone, but the row is still locked and committed as Clean.
            Assert.False(File.Exists(_context.CleanPath(record.Id)));

            StorageMaintenanceReport during = await _context.EnforceAsync();

            Assert.Equal(1, during.Detected(StorageFinding.RecordBusy));
            Assert.Equal(0, during.Detected(StorageFinding.MissingBytes));
            Assert.Equal(0, during.TotalResolved);
            Assert.Equal(24, await _context.GetChargedBytesAsync(ownerId));
        }
        finally
        {
            pause.Gate.Release();
        }

        Assert.Equal(HttpStatusCode.NoContent, (await delete.WaitAsync(TimeSpan.FromSeconds(30))).StatusCode);
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        StorageMaintenanceReport after = await _context.EnforceAsync();
        Assert.Equal(0, after.Detected(StorageFinding.RecordBusy));
        Assert.Equal(0, after.Detected(StorageFinding.MissingBytes));
    }

    [Fact]
    public async Task OwnerDeleteWaitsForMaintenanceRowLock_ThenCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord record = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 24);
        await _context.InsertAsync(record);
        WriteFile(_context.CleanPath(record.Id), 24, Old);
        WriteFile(_context.QuarantinePath(record.Id), 24, Old);
        // Pauses maintenance right after its SKIP LOCKED re-check locked the record's row.
        var pause = new CommandPauseInterceptor(
            command => command.CommandText.Contains("FOR UPDATE SKIP LOCKED", StringComparison.Ordinal)
                && command.CommandText.Contains("NOT IN", StringComparison.Ordinal),
            afterExecution: true);
        using WebApplicationFactory<Program> maintenanceHost = _context.WithInterceptors(pause);
        Task<StorageMaintenanceReport> run = Task.Run(() =>
            _context.EnforceAsync(services: maintenanceHost.Services));
        await pause.Gate.WaitUntilReachedAsync();

        using HttpClient client = _context.CreateClient();
        Task<HttpResponseMessage> delete = Task.Run(() => _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", ownerId));
        try
        {
            await _context.WaitForRowLockWaiterAsync();
            Assert.False(delete.IsCompleted);
            Assert.True(File.Exists(_context.CleanPath(record.Id)));
        }
        finally
        {
            pause.Gate.Release();
        }

        StorageMaintenanceReport report = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, report.Detected(StorageFinding.DuplicateCopy));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(HttpStatusCode.NoContent, (await delete.WaitAsync(TimeSpan.FromSeconds(30))).StatusCode);
        Assert.False(File.Exists(_context.CleanPath(record.Id)));
        Assert.False(File.Exists(_context.QuarantinePath(record.Id)));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Equal(FileStorageState.Deleted, (await _context.LoadRecordAsync(record.Id))!.StorageState);
    }

    [Fact]
    public async Task GlobalMaintenanceLockHeldElsewhere_RunChangesNothing_ThenRunsAfterRelease()
    {
        string orphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        string before = await _context.SnapshotAsync();
        await using DatabaseSession other = await _context.OpenSessionAsync();
        await other.ExecuteAsync("SELECT pg_advisory_lock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));

        StorageMaintenanceReport skipped = await _context.EnforceAsync();

        Assert.False(skipped.LockAcquired);
        Assert.Equal(0, skipped.TotalResolved);
        Assert.Equal(0, skipped.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(before, await _context.SnapshotAsync());
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Storage maintenance run skipped because another run holds the maintenance lock.",
            StringComparison.Ordinal));

        await other.ExecuteAsync("SELECT pg_advisory_unlock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));
        StorageMaintenanceReport ran = await _context.EnforceAsync();

        Assert.True(ran.LockAcquired);
        Assert.Equal(1, ran.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public async Task ConcurrentRuns_OnlyOneHoldsTheLock_AndNoLockLeaks()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await _context.InsertAsync(NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8));
        string orphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        // Run A pauses at its first records page, while holding the global run lock.
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("ORDER BY f.\"Id\"", StringComparison.Ordinal));
        using WebApplicationFactory<Program> hostA = _context.WithInterceptors(pause);
        Task<StorageMaintenanceReport> runA = Task.Run(() => _context.EnforceAsync(services: hostA.Services));
        StorageMaintenanceReport runB;
        try
        {
            await pause.Gate.WaitUntilReachedAsync();
            Assert.Equal(1, await _context.CountAdvisoryLocksAsync(StorageLockKeys.MaintenanceRunKey, granted: true));

            runB = await _context.EnforceAsync();
        }
        finally
        {
            pause.Gate.Release();
        }

        StorageMaintenanceReport reportA = await runA.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(reportA.LockAcquired);
        Assert.False(runB.LockAcquired);
        Assert.Equal(0, runB.TotalResolved);
        Assert.Equal(1, reportA.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, reportA.Detected(StorageFinding.MissingBytes));
        Assert.False(File.Exists(orphan));
        Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.MaintenanceRunKey));
    }

    // ------------------------------------------------------------------ cancellation

    [Fact]
    public async Task PreCancelledRun_ChangesNothing_AndLeaksNoLock()
    {
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        WriteFile(_context.NewTempPath(), 4, Old);
        string before = await _context.SnapshotAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _context.RunAsync(StorageMaintenanceMode.Enforce, cancellationToken: cancelled.Token));

        Assert.Equal(before, await _context.SnapshotAsync());
        Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.MaintenanceRunKey));
        StorageMaintenanceReport rerun = await _context.EnforceAsync();
        Assert.Equal(1, rerun.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, rerun.Resolved(StorageFinding.ExpiredTempFile));
    }

    [Fact]
    public async Task RunCancelledMidPass_StopsAfterCurrentItem_LeaksNoLocks_AndRerunConverges()
    {
        Guid[] orphans = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        foreach (Guid orphanId in orphans)
        {
            WriteFile(_context.QuarantinePath(orphanId), 4, Old);
        }

        // Pauses before the second candidate's file-lock attempt; the first was processed.
        int tryLocks = 0;
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("pg_try_advisory_xact_lock", StringComparison.Ordinal)
            && Interlocked.Increment(ref tryLocks) == 2);
        using WebApplicationFactory<Program> host = _context.WithInterceptors(pause);
        using var cancellation = new CancellationTokenSource();
        Task<StorageMaintenanceReport> run = Task.Run(() => _context.RunAsync(
            StorageMaintenanceMode.Enforce,
            services: host.Services,
            cancellationToken: cancellation.Token));
        await pause.Gate.WaitUntilReachedAsync();
        await cancellation.CancelAsync();
        pause.Gate.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, orphans.Count(orphanId => File.Exists(_context.QuarantinePath(orphanId))));
        List<AuditEvent> removals = await _context.LoadAuditsAsync();
        Guid removedId = Assert.Single(removals).FileRecordId!.Value;
        Assert.False(File.Exists(_context.QuarantinePath(removedId)));
        Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.MaintenanceRunKey));
        foreach (Guid orphanId in orphans)
        {
            Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.GetFileKey(orphanId)));
        }

        StorageMaintenanceReport rerun = await _context.EnforceAsync();
        Assert.Equal(2, rerun.Resolved(StorageFinding.OrphanedFile));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(3, (await _context.LoadAuditsAsync()).Count);
    }

    // ------------------------------------------------------------------ hostile entries

    [Fact]
    public async Task UnexpectedEntriesAndLinks_AreNeverDeleted_AndLinkTargetsStayIntact()
    {
        string outside = _context.OutsideRootPath;
        byte[] secret = "outside-secret-content"u8.ToArray();
        string outsideFile = Path.Combine(outside, "target.bin");
        await File.WriteAllBytesAsync(outsideFile, secret);
        File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow - Old);
        string hardTarget = Path.Combine(outside, "hard-target.bin");
        await File.WriteAllBytesAsync(hardTarget, secret);
        string outsideDirectory = Directory.CreateDirectory(Path.Combine(outside, "directory")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(outsideDirectory, "inner.bin"), secret);
        string upperName = $"{Guid.NewGuid():N}".ToUpperInvariant() + ".quarantine";

        var unexpected = new List<string>
        {
            WriteFile(Path.Combine(factory.QuarantineRootPath, "evil-name.pdf"), 4, Old),
            WriteFile(Path.Combine(factory.QuarantineRootPath, upperName), 4, Old),
            WriteFile(Path.Combine(factory.QuarantineRootPath, $"{Guid.NewGuid():N}.tmp"), 4, Old),
            Directory.CreateDirectory(_context.QuarantinePath(Guid.NewGuid())).FullName,
            File.CreateSymbolicLink(_context.QuarantinePath(Guid.NewGuid()), outsideFile).FullName,
            Directory.CreateSymbolicLink(_context.QuarantinePath(Guid.NewGuid()), outsideDirectory).FullName,
            WriteFile(Path.Combine(factory.CleanRootPath, "evil-name.pdf"), 4, Old),
            File.CreateSymbolicLink(_context.CleanPath(Guid.NewGuid()), outsideFile).FullName,
            File.CreateSymbolicLink(_context.NewTempPath(), outsideFile).FullName,
            Directory.CreateDirectory(_context.NewTempPath()).FullName,
            WriteFile(Path.Combine(factory.TempRootPath, "evil-name.tmp"), 4, Old),
            WriteFile(Path.Combine(factory.TempRootPath, $"{Guid.NewGuid():N}".ToUpperInvariant() + ".tmp"), 4, Old)
        };
        // A hard link with a generated name shares its bytes with another name, so removing
        // it would not free them: it is reported as unverifiable and kept.
        Guid hardLinkId = Guid.NewGuid();
        CreateHardLink(hardTarget, _context.QuarantinePath(hardLinkId));
        File.SetLastWriteTimeUtc(hardTarget, DateTime.UtcNow - Old);

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(unexpected.Count, report.Detected(StorageFinding.UnexpectedEntry));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableEntry));
        // Every unexpected entry is still there, and links are still links.
        Assert.All(unexpected, path => Assert.True(Path.Exists(path), path));
        Assert.Equal(4, unexpected.Count(path => new FileInfo(path).LinkTarget is not null));

        Assert.True(File.Exists(_context.QuarantinePath(hardLinkId)));
        Assert.Equal(secret, await File.ReadAllBytesAsync(outsideFile));
        Assert.Equal(secret, await File.ReadAllBytesAsync(hardTarget));
        Assert.Equal(secret, await File.ReadAllBytesAsync(Path.Combine(outsideDirectory, "inner.bin")));
        Assert.Equal(0, (await _context.EnforceAsync()).TotalResolved);
        _context.AssertLogsContainNo("evil-name", upperName, upperName.ToLowerInvariant());
    }

    // ------------------------------------------------------------------ permissions

    [Fact]
    public async Task UnreadableQuarantineRoot_SkipsDependentPasses_WhileOtherAreasStillRun()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord missing = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord failed = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 8, DateTimeOffset.UtcNow.AddDays(-5));
        failed.ScanCompletedAtUtc = DateTimeOffset.UtcNow.AddDays(-5);
        await _context.InsertAsync(missing, failed);
        WriteFile(_context.QuarantinePath(failed.Id), 8, Old);
        string quarantineOrphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        string cleanOrphan = WriteFile(_context.CleanPath(Guid.NewGuid()), 4, Old);
        string expiredTemp = WriteFile(_context.NewTempPath(), 4, Old);
        StorageMaintenanceReport report;

        // The area cannot be listed, but its marker can still be opened.
        SetDirectoryMode(factory.QuarantineRootPath, UnixFileMode.UserExecute);
        try
        {
            report = await _context.EnforceAsync(options => options.ScanFailedRetentionDays = 1);
        }
        finally
        {
            RestoreDirectoryMode(factory.QuarantineRootPath);
        }

        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableRoot));
        // The records pass and failed-scan retention need both roots and were skipped.
        Assert.Equal(0, report.Detected(StorageFinding.MissingBytes));
        Assert.Equal(0, report.Detected(StorageFinding.ExpiredFailedScan));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(failed.Id))!.Status);
        Assert.Equal(16, await _context.GetChargedBytesAsync(ownerId));
        Assert.True(File.Exists(quarantineOrphan));
        // Clean and temp roots were verified independently.
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(cleanOrphan));
        Assert.Equal(1, report.Resolved(StorageFinding.ExpiredTempFile));
        Assert.False(File.Exists(expiredTemp));

        StorageMaintenanceReport restored = await _context.EnforceAsync(options => options.ScanFailedRetentionDays = 1);
        Assert.Equal(0, restored.Detected(StorageFinding.UnverifiableRoot));
        Assert.Equal(1, restored.Detected(StorageFinding.MissingBytes));
        Assert.Equal(1, restored.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, restored.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(8, await _context.GetChargedBytesAsync(ownerId));
        _context.AssertLogsContainNo();
    }

    [Fact]
    public async Task UnreadableTempRoot_SkipsOnlyTempRetention()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        string expiredTemp = WriteFile(_context.NewTempPath(), 4, Old);
        string orphan = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        StorageMaintenanceReport report;

        // The area cannot be listed, but its marker can still be opened.
        SetDirectoryMode(factory.TempRootPath, UnixFileMode.UserExecute);
        try
        {
            report = await _context.EnforceAsync();
        }
        finally
        {
            RestoreDirectoryMode(factory.TempRootPath);
        }

        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableRoot));
        Assert.Equal(0, report.Detected(StorageFinding.ExpiredTempFile));
        Assert.True(File.Exists(expiredTemp));
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(orphan));
    }

    // r-- lists names but cannot open the marker, so the complete run is skipped;
    // --x opens the marker but cannot list, so the area fails verification as a whole;
    // r-x inspects entries but cannot unlink them, so each removal is unconfirmed.
    [Theory]
    [InlineData(UnixFileMode.UserRead, StorageFinding.UnverifiableRoot, 0)]
    [InlineData(UnixFileMode.UserExecute, StorageFinding.UnverifiableRoot, 1)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserExecute, StorageFinding.UnverifiableEntry, 2)]
    public async Task QuarantineEntriesThatCannotBeInspectedOrRemoved_AreKeptWithoutAudit(
        UnixFileMode mode,
        StorageFinding expectedFinding,
        long expectedCount)
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        await _context.InsertAsync(deleted);
        Guid orphanId = Guid.NewGuid();
        string orphan = WriteFile(_context.QuarantinePath(orphanId), 4, Old);
        string leftover = WriteFile(_context.QuarantinePath(deleted.Id), 8, Old);
        StorageMaintenanceReport report;

        SetDirectoryMode(factory.QuarantineRootPath, mode);
        try
        {
            report = await _context.EnforceAsync();
        }
        finally
        {
            RestoreDirectoryMode(factory.QuarantineRootPath);
        }

        Assert.Equal(
            mode == UnixFileMode.UserRead,
            report.Outcome == StorageMaintenanceOutcome.Skipped);
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(expectedCount, report.Detected(expectedFinding));
        // Inspectable entries are still classified; only their removal fails.
        long classified = expectedFinding == StorageFinding.UnverifiableEntry ? 1 : 0;
        Assert.Equal(classified, report.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(classified, report.Detected(StorageFinding.DeletedRecordFile));
        Assert.True(File.Exists(orphan));
        Assert.True(File.Exists(leftover));
        Assert.Empty(await _context.LoadAuditsAsync());
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));

        StorageMaintenanceReport restored = await _context.EnforceAsync();
        Assert.Equal(1, restored.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, restored.Resolved(StorageFinding.DeletedRecordFile));
        _context.AssertLogsContainNo();
    }

    // ------------------------------------------------------------------ report-only and limits

    [Fact]
    public async Task ReportOnly_DetectsEveryFindingWithoutAnyChange_ThenEnforceResolvesOnlyResolvableOnes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-10);
        FileRecord missing = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord sizeMismatch = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord duplicate = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 8);
        FileRecord misplaced = NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine, 8);
        FileRecord unpromoted = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord busy = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord failed = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 8, old);
        failed.ScanCompletedAtUtc = old;
        failed.LastScanFailureCode = ScanFailureCode.Timeout;
        FileRecord recentlyDeleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        FileRecord expiredDeleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8, old);
        await _context.InsertAsync(missing, sizeMismatch, duplicate, misplaced, unpromoted, busy, failed, recentlyDeleted, expiredDeleted);
        WriteFile(_context.CleanPath(sizeMismatch.Id), 7, Old);
        WriteFile(_context.QuarantinePath(duplicate.Id), 8, Old);
        WriteFile(_context.CleanPath(duplicate.Id), 8, Old);
        WriteFile(_context.CleanPath(misplaced.Id), 8, Old);
        WriteFile(_context.QuarantinePath(unpromoted.Id), 8, Old);
        WriteFile(_context.QuarantinePath(failed.Id), 8, Old);
        WriteFile(_context.CleanPath(recentlyDeleted.Id), 8, Old);
        Guid orphanId = Guid.NewGuid();
        Guid inFlightId = Guid.NewGuid();
        WriteFile(_context.QuarantinePath(orphanId), 4, Old);
        WriteFile(_context.QuarantinePath(inFlightId), 4, Old);
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, TimeSpan.FromMinutes(1));
        File.SetLastWriteTimeUtc(WriteFile(_context.CleanPath(Guid.NewGuid()), 4), DateTime.UtcNow.AddHours(3));
        WriteFile(_context.NewTempPath(), 4, Old);
        WriteFile(_context.NewTempPath(), 4, TimeSpan.FromMinutes(1));
        WriteFile(Path.Combine(factory.QuarantineRootPath, "evil-name.pdf"), 4, Old);
        long chargedBefore = await _context.GetChargedBytesAsync(ownerId);
        Action<StorageMaintenanceOptions> retention = options =>
        {
            options.ScanFailedRetentionDays = 1;
            options.DeletedRecordRetentionDays = 1;
        };

        StorageMaintenanceReport reportOnly;
        await using (DatabaseSession locks = await _context.OpenSessionAsync())
        {
            await locks.BeginAsync();
            await locks.ExecuteAsync("SELECT pg_advisory_xact_lock(@key)", ("key", StorageLockKeys.GetFileKey(inFlightId)));
            await locks.ExecuteAsync("""SELECT 1 FROM "FileRecords" WHERE "Id" = @id FOR UPDATE""", ("id", busy.Id));
            string before = await _context.SnapshotAsync();

            reportOnly = await _context.ReportAsync(retention);

            Assert.Equal(before, await _context.SnapshotAsync());
        }

        var expected = new Dictionary<StorageFinding, long>
        {
            [StorageFinding.OrphanedFile] = 1,
            [StorageFinding.DeletedRecordFile] = 1,
            [StorageFinding.RecentEntry] = 2,
            [StorageFinding.FutureTimestamp] = 1,
            [StorageFinding.InFlightEntry] = 1,
            [StorageFinding.ExpiredTempFile] = 1,
            [StorageFinding.UnexpectedEntry] = 1,
            [StorageFinding.MissingBytes] = 1,
            [StorageFinding.SizeMismatch] = 1,
            [StorageFinding.DuplicateCopy] = 1,
            [StorageFinding.MisplacedCopy] = 1,
            [StorageFinding.UnpromotedCopy] = 1,
            [StorageFinding.RecordBusy] = 1,
            [StorageFinding.ExpiredFailedScan] = 1,
            [StorageFinding.ExpiredDeletedRecord] = 1
        };
        foreach (StorageFinding finding in Enum.GetValues<StorageFinding>())
        {
            Assert.True(
                expected.GetValueOrDefault(finding) == reportOnly.Detected(finding),
                $"{finding}: expected {expected.GetValueOrDefault(finding)}, detected {reportOnly.Detected(finding)}");
            Assert.Equal(0, reportOnly.Resolved(finding));
        }

        Assert.Equal(chargedBefore, await _context.GetChargedBytesAsync(ownerId));

        // With the locks released, Enforce resolves exactly the resolvable findings.
        StorageMaintenanceReport enforce = await _context.EnforceAsync(retention);

        Assert.Equal(2, enforce.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, enforce.Resolved(StorageFinding.DeletedRecordFile));
        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredDeletedRecord));
        Assert.Equal(6, enforce.TotalResolved);
        Assert.Equal(2, enforce.Detected(StorageFinding.MissingBytes));
        // Retention released exactly the failed scan's size; nothing else changed the charge.
        Assert.Equal(chargedBefore - failed.SizeBytes, await _context.GetChargedBytesAsync(ownerId));
        foreach (FileRecord retained in new[] { missing, sizeMismatch, duplicate, misplaced, unpromoted, busy })
        {
            FileRecord after = (await _context.LoadRecordAsync(retained.Id))!;
            Assert.Equal(retained.Status, after.Status);
            Assert.Equal(retained.StorageState, after.StorageState);
        }

        await _context.AssertNoUnchargedRetainedBytesAsync();
    }

    [Fact]
    public async Task CircuitBreaker_TakesNoActionInAPassAboveTheLimit_ButOtherPassesProceed()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        await _context.InsertAsync(deleted);
        string[] quarantineCandidates =
        [
            WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old),
            WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old),
            WriteFile(_context.QuarantinePath(deleted.Id), 8, Old)
        ];
        string cleanOrphan = WriteFile(_context.CleanPath(Guid.NewGuid()), 4, Old);

        StorageMaintenanceReport report = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 2);

        Assert.Equal(1, report.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(3, report.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(1, report.Detected(StorageFinding.DeletedRecordFile));
        Assert.All(quarantineCandidates, path => Assert.True(File.Exists(path)));
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(cleanOrphan));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            "Storage maintenance pass Quarantine found 3 candidates above the per-pass limit 2; no actions were taken.",
            StringComparison.Ordinal));

        StorageMaintenanceReport raised = await _context.EnforceAsync(options => options.MaximumActionsPerPass = 3);
        Assert.Equal(0, raised.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(2, raised.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(1, raised.Resolved(StorageFinding.DeletedRecordFile));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
    }
}
