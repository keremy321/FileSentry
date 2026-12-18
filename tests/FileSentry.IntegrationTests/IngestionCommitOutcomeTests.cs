using System.Net;
using System.Net.Http.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Scanning;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Commit acknowledgement failures during ingestion. Invariant: committed bytes are never
// removed by any path (ingestion cleanup, reconciliation, or retention), and bytes of an
// upload whose outcome is unknown are kept until the per-file lock proves no row exists.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class IngestionCommitOutcomeTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int UploadSize = 4096;

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task LostAcknowledgement_ResolvedCommitted_Returns202_AndBytesAreNeverReconciledAway()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        var interceptor = new CommitFaultInterceptor(CommitFault.LostAcknowledgement);
        using WebApplicationFactory<Program> host = _context.WithInterceptors(interceptor);
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        FileUploadResponse upload = await response.Content.ReadFromJsonAsync<FileUploadResponse>()
            ?? throw new InvalidOperationException("Upload response was empty.");
        Assert.Equal(interceptor.FileId, upload.FileId);
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Upload {upload.FileId} was committed although its commit acknowledgement failed (TimeoutException)",
            StringComparison.Ordinal));
        await AssertCommittedAndSurvivesMaintenanceAsync(upload.FileId, ownerId);
    }

    [Fact]
    public async Task DefiniteNotCommitted_RemovesQuarantineBytes_AndChargesNothing()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        var interceptor = new CommitFaultInterceptor(CommitFault.RollBackThenFail);
        using WebApplicationFactory<Program> host = _context.WithInterceptors(interceptor);
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Guid fileId = interceptor.FileId ?? throw new InvalidOperationException("No upload was intercepted.");
        Assert.Null(await _context.LoadRecordAsync(fileId));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Empty(await _context.LoadAuditsAsync(fileId));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Upload {fileId} was not committed after its commit failed (TimeoutException)",
            StringComparison.Ordinal));
        _context.AssertLogsContainNo();
        // The controller boundary logs the exception type and a controlled code only: the
        // exception object (message, stack, storage paths) is never handed to the logger.
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Secure file ingestion failed (TimeoutException). ErrorCode=UPLOAD_FAILED",
            StringComparison.Ordinal));
        Assert.DoesNotContain(factory.LoggedExceptions, entry =>
            entry.Category.EndsWith(".FilesController", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DatabaseConnectionKilledBeforeCommit_ResolvesNotCommitted_AndRemovesBytes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        var pause = new CommitPauseInterceptor();
        using WebApplicationFactory<Program> host = _context.WithInterceptors(pause);
        using HttpClient client = _context.CreateClient(host);

        Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));
        Guid fileId;
        try
        {
            fileId = await pause.Gate.WaitUntilReachedAsync()
                ?? throw new InvalidOperationException("The upload was not identified.");
            Assert.True(File.Exists(_context.QuarantinePath(fileId)));
            // A real broken connection: the server aborts the transaction and frees its locks.
            await _context.TerminateLockHolderAsync(StorageLockKeys.GetFileKey(fileId));
        }
        finally
        {
            pause.Gate.Release();
        }

        HttpResponseMessage response = await upload.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Null(await _context.LoadRecordAsync(fileId));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Upload {fileId} was not committed after its commit failed",
            StringComparison.Ordinal));

        // The host's pool recovers: the next upload succeeds normally.
        HttpResponseMessage next = await _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));
        Assert.Equal(HttpStatusCode.Accepted, next.StatusCode);
        Assert.Equal(UploadSize, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task UnknownOutcome_TransactionRolledBack_KeepsBytesUntilLockIsFreeAndFileIsOld()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        Task? holderAcquired = null;
        var interceptor = new CommitFaultInterceptor(CommitFault.FailBeforeCommit, async fileId =>
        {
            // Queue a session-level lock request behind the upload's transaction lock. When the
            // upload rolls back, PostgreSQL grants it to this first waiter, so the resolver can
            // only time out: the outcome is Unknown although the row never committed.
            long fileKey = StorageLockKeys.GetFileKey(fileId);
            holderAcquired = holder.ExecuteInBackground("SELECT pg_advisory_lock(@key)", ("key", fileKey));
            await _context.WaitForAdvisoryLockAsync(fileKey, granted: false);
        });
        using WebApplicationFactory<Program> host = _context.WithInterceptors(interceptor);
        using HttpClient client = _context.CreateClient(host);
        long started = TimeProvider.System.GetTimestamp();

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(TimeProvider.System.GetElapsedTime(started)
            >= IngestionCommitResolver.LockWaitTimeout - TimeSpan.FromMilliseconds(500));
        Guid fileId = interceptor.FileId ?? throw new InvalidOperationException("No upload was intercepted.");
        await holderAcquired!.WaitAsync(TimeSpan.FromSeconds(30));
        string quarantinePath = _context.QuarantinePath(fileId);
        Assert.Null(await _context.LoadRecordAsync(fileId));
        Assert.True(File.Exists(quarantinePath));
        Assert.Equal(UploadSize, new FileInfo(quarantinePath).Length);
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Commit outcome of upload {fileId} is unknown after its commit failed (TimeoutException)",
            StringComparison.Ordinal));

        // Another session still holds the file lock (for example a stuck original backend).
        SetAge(quarantinePath, Old);
        StorageMaintenanceReport whileLocked = await _context.EnforceAsync();
        Assert.Equal(1, whileLocked.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(0, whileLocked.TotalResolved);
        Assert.True(File.Exists(quarantinePath));

        await holder.ExecuteAsync(
            "SELECT pg_advisory_unlock(@key)",
            ("key", StorageLockKeys.GetFileKey(fileId)));

        // The lock is free but the bytes look recent: age is a second guard.
        File.SetLastWriteTimeUtc(quarantinePath, DateTime.UtcNow);
        StorageMaintenanceReport recent = await _context.EnforceAsync();
        Assert.Equal(1, recent.Detected(StorageFinding.RecentEntry));
        Assert.Equal(0, recent.TotalResolved);
        Assert.True(File.Exists(quarantinePath));

        SetAge(quarantinePath, Old);
        StorageMaintenanceReport removed = await _context.EnforceAsync();
        Assert.Equal(1, removed.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(quarantinePath));
        AuditEvent removal = Assert.Single(await _context.LoadAuditsAsync(fileId));
        Assert.Equal(AuditEventType.OrphanedStorageRemoved, removal.EventType);
        Assert.Null(removal.ActorUserId);
        Assert.Null(removal.PreviousStatus);
        Assert.Null(removal.NewStatus);
        Assert.Equal(removed.CorrelationId, removal.CorrelationId);
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        _context.AssertLogsContainNo();
    }

    [Fact]
    public async Task UnknownOutcome_TransactionCommitted_KeepsBytesAndChargeForever()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        var interceptor = new CommitFaultInterceptor(CommitFault.LostAcknowledgement, async fileId =>
        {
            // Runs after the real commit released the per-file lock: a session lock that is
            // granted now makes the resolver time out although the row is committed.
            long fileKey = StorageLockKeys.GetFileKey(fileId);
            Assert.True(await holder.ScalarAsync<bool>("SELECT pg_try_advisory_lock(@key)", ("key", fileKey)));
            Assert.Equal(1, await _context.CountAdvisoryLocksAsync(fileKey, granted: true));
        });
        using WebApplicationFactory<Program> host = _context.WithInterceptors(interceptor);
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(UploadSize));

        // The request fails exactly as before the resolver existed...
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Guid fileId = interceptor.FileId ?? throw new InvalidOperationException("No upload was intercepted.");
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Commit outcome for upload {fileId} could not be resolved",
            StringComparison.Ordinal));
        Assert.Contains(factory.LogMessages, message => message.Contains(
            $"Commit outcome of upload {fileId} is unknown",
            StringComparison.Ordinal));

        // ...but the upload is committed: it appears in the owner's list and is charged, so a
        // client retry would create a second, separately charged upload.
        HttpResponseMessage list = await _context.SendAsync(client, HttpMethod.Get, "/api/v1/files", ownerId);
        List<FileMetadataResponse> files = await list.Content.ReadFromJsonAsync<List<FileMetadataResponse>>()
            ?? throw new InvalidOperationException("List response was empty.");
        Assert.Equal(fileId, Assert.Single(files).FileId);

        await holder.ExecuteAsync("SELECT pg_advisory_unlock(@key)", ("key", StorageLockKeys.GetFileKey(fileId)));
        await AssertCommittedAndSurvivesMaintenanceAsync(fileId, ownerId);

        // The record remains ordinary scanner work and is promoted after a clean scan.
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var workflow = scope.ServiceProvider.GetRequiredService<FileScanWorkflowService>();
        FileScanJob job = await workflow.TryClaimNextAsync(default)
            ?? throw new InvalidOperationException("The committed upload was not claimable.");
        Assert.Equal(fileId, job.FileRecordId);
        Assert.True(await workflow.CompleteAndFinalizeAsync(job, ClamAvScanResult.Clean(), default));
        FileRecord clean = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.Clean, clean.Status);
        Assert.True(File.Exists(_context.CleanPath(fileId)));
        Assert.Equal(UploadSize, await _context.GetChargedBytesAsync(ownerId));
    }

    // A committed upload: row, UploadAccepted audit, bytes and charge. Two Enforce runs (with
    // the bytes backdated far beyond MinimumAge) must treat the bytes as owned by the record.
    private async Task AssertCommittedAndSurvivesMaintenanceAsync(Guid fileId, Guid ownerId)
    {
        FileRecord record = await _context.LoadRecordAsync(fileId)
            ?? throw new InvalidOperationException("The committed record is missing.");
        Assert.Equal(FileRecordStatus.PendingScan, record.Status);
        Assert.Equal(FileStorageState.Quarantine, record.StorageState);
        Assert.Contains(
            await _context.LoadAuditsAsync(fileId),
            auditEvent => auditEvent.EventType == AuditEventType.UploadAccepted);
        string quarantinePath = _context.QuarantinePath(fileId);
        Assert.Equal(UploadSize, new FileInfo(quarantinePath).Length);
        Assert.Equal(UploadSize, await _context.GetChargedBytesAsync(ownerId));
        Assert.Empty(ListNames(factory.TempRootPath));

        SetAge(quarantinePath, Old);
        for (int run = 0; run < 2; run++)
        {
            StorageMaintenanceReport report = await _context.EnforceAsync();
            Assert.True(report.LockAcquired);
            Assert.Equal(0, report.Detected(StorageFinding.OrphanedFile));
            Assert.Equal(0, report.Detected(StorageFinding.MissingBytes));
            Assert.Equal(0, report.TotalResolved);
            Assert.True(File.Exists(quarantinePath));
        }

        FileRecord after = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(record.UpdatedAtUtc, after.UpdatedAtUtc);
        Assert.Equal(record.Status, after.Status);
        Assert.Equal(UploadSize, await _context.GetChargedBytesAsync(ownerId));
        Assert.DoesNotContain(
            await _context.LoadAuditsAsync(fileId),
            auditEvent => auditEvent.EventType == AuditEventType.OrphanedStorageRemoved);
        await _context.AssertNoUnchargedRetainedBytesAsync();
    }
}
