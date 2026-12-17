using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FileSentry.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class StorageMaintenanceSmokeCollection : ICollectionFixture<AuthenticationApiFactory>
{
    public const string Name = "Storage Maintenance Smoke";
}

// Minimal end-to-end checks of the ingestion commit resolver and the maintenance runner
// against real PostgreSQL. The full reconciliation and retention matrix lives elsewhere.
[Collection(StorageMaintenanceSmokeCollection.Name)]
public sealed class StorageMaintenanceSmokeTests(AuthenticationApiFactory factory)
{
    [Fact]
    public async Task LostCommitAcknowledgement_ResolvedAsCommitted_ReturnsAcceptedAndKeepsBytes()
    {
        Guid ownerId = await CreateOwnerAsync();
        var interceptor = new CommittedFaultInterceptor(_ => Task.CompletedTask);
        using WebApplicationFactory<Program> faultFactory = WithInterceptor(interceptor);
        using HttpClient client = CreateClient(faultFactory);

        HttpResponseMessage response = await UploadAsync(client, ownerId);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        FileUploadResponse upload = await response.Content.ReadFromJsonAsync<FileUploadResponse>()
            ?? throw new InvalidOperationException("Upload response was empty.");
        Assert.Equal(upload.FileId, interceptor.FileId);
        Assert.True(File.Exists(QuarantinePath(upload.FileId)));
        Assert.Equal(upload.SizeBytes, await GetChargedBytesAsync(ownerId));
        Assert.Contains(factory.LogMessages, message =>
            message.Contains($"Upload {upload.FileId} was committed although", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownCommitOutcome_WhenActuallyCommitted_NeverRemovesCommittedBytes()
    {
        Guid ownerId = await CreateOwnerAsync();
        AsyncServiceScope? holderScope = null;
        var interceptor = new CommittedFaultInterceptor(async fileId =>
        {
            // Runs after the real commit released the per-file lock: a session lock taken now
            // makes the resolver time out even though the row is committed.
            holderScope = factory.Services.CreateAsyncScope();
            var holder = holderScope.Value.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            await holder.Database.OpenConnectionAsync();
            bool acquired = await holder.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_lock({StorageLockKeys.GetFileKey(fileId)}) AS \"Value\"")
                .SingleAsync();
            Assert.True(acquired);
        });
        using WebApplicationFactory<Program> faultFactory = WithInterceptor(interceptor);
        using HttpClient client = CreateClient(faultFactory);

        try
        {
            long started = TimeProvider.System.GetTimestamp();
            HttpResponseMessage response = await UploadAsync(client, ownerId);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            // The resolver waited for the per-file lock until its lock timeout expired.
            Assert.True(TimeProvider.System.GetElapsedTime(started)
                >= IngestionCommitResolver.LockWaitTimeout - TimeSpan.FromMilliseconds(500));
            Guid fileId = interceptor.FileId ?? throw new InvalidOperationException("No upload was intercepted.");
            FileRecord record = await LoadRecordAsync(fileId)
                ?? throw new InvalidOperationException("The committed record is missing.");
            Assert.True(File.Exists(QuarantinePath(fileId)));
            Assert.Equal(record.SizeBytes, await GetChargedBytesAsync(ownerId));
            Assert.Contains(factory.LogMessages, message =>
                message.Contains($"Commit outcome of upload {fileId} is unknown", StringComparison.Ordinal));
            Assert.Contains(factory.LogMessages, message =>
                message.Contains(
                    $"Commit outcome for upload {fileId} could not be resolved (PostgresException)",
                    StringComparison.Ordinal));
        }
        finally
        {
            if (holderScope is AsyncServiceScope scope)
            {
                await scope.DisposeAsync();
            }
        }

        Guid committedId = interceptor.FileId!.Value;
        File.SetLastWriteTimeUtc(QuarantinePath(committedId), DateTime.UtcNow.AddHours(-2));
        StorageMaintenanceReport first = await RunMaintenanceAsync("Enforce");
        StorageMaintenanceReport second = await RunMaintenanceAsync("Enforce");

        Assert.True(first.LockAcquired);
        Assert.True(File.Exists(QuarantinePath(committedId)));
        Assert.Equal(0, first.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, second.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(FileRecordStatus.PendingScan, (await LoadRecordAsync(committedId))!.Status);
        Assert.False(await HasAuditAsync(committedId, AuditEventType.OrphanedStorageRemoved));
    }

    [Fact]
    public async Task OldOrphan_IsReportedInReportOnlyAndRemovedInEnforce()
    {
        Guid orphanId = Guid.NewGuid();
        string path = QuarantinePath(orphanId);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));

        StorageMaintenanceReport reportOnly = await RunMaintenanceAsync("ReportOnly");

        Assert.True(reportOnly.LockAcquired);
        Assert.Equal(1, reportOnly.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, reportOnly.TotalResolved);
        Assert.True(File.Exists(path));

        StorageMaintenanceReport enforce = await RunMaintenanceAsync("Enforce");

        Assert.Equal(1, enforce.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(path));
        Assert.True(await HasAuditAsync(orphanId, AuditEventType.OrphanedStorageRemoved));
        Assert.DoesNotContain(factory.LogMessages, message =>
            message.Contains(factory.StorageRootPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OldTempFile_HeldByAnotherHandle_IsKeptUntilReleased()
    {
        string path = Path.Combine(factory.TempRootPath, $"{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(path, [1]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));

        using (File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            StorageMaintenanceReport held = await RunMaintenanceAsync("Enforce");

            Assert.Equal(1, held.Detected(StorageFinding.InFlightEntry));
            Assert.Equal(0, held.Resolved(StorageFinding.ExpiredTempFile));
            Assert.True(File.Exists(path));
        }

        StorageMaintenanceReport released = await RunMaintenanceAsync("Enforce");

        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredTempFile));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Retention_DeletesExpiredFailedScanAndPurgesOldDeletedRecord()
    {
        Guid ownerId = await CreateOwnerAsync();
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-3);
        FileRecord failed = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, old);
        failed.ScanCompletedAtUtc = old;
        failed.LastScanFailureCode = ScanFailureCode.ScannerUnavailable;
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, old);
        FileRecord infectedDeleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, old);
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            dbContext.FileRecords.AddRange(failed, deleted, infectedDeleted);
            dbContext.ScanAttempts.Add(new ScanAttempt
            {
                Id = Guid.NewGuid(),
                FileRecordId = infectedDeleted.Id,
                AttemptNumber = 1,
                StartedAtUtc = old,
                CompletedAtUtc = old,
                Result = ScanAttemptResult.Infected
            });
            await dbContext.SaveChangesAsync();
        }

        await File.WriteAllBytesAsync(QuarantinePath(failed.Id), new byte[failed.SizeBytes]);
        Assert.Equal(failed.SizeBytes, await GetChargedBytesAsync(ownerId));
        var retention = new Dictionary<string, string?>
        {
            ["StorageMaintenance:ScanFailedRetentionDays"] = "1",
            ["StorageMaintenance:DeletedRecordRetentionDays"] = "1"
        };

        StorageMaintenanceReport reportOnly = await RunMaintenanceAsync("ReportOnly", retention);

        Assert.Equal(1, reportOnly.Detected(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, reportOnly.Detected(StorageFinding.ExpiredDeletedRecord));
        Assert.Equal(0, reportOnly.TotalResolved);
        Assert.Equal(FileRecordStatus.ScanFailed, (await LoadRecordAsync(failed.Id))!.Status);

        StorageMaintenanceReport enforce = await RunMaintenanceAsync("Enforce", retention);

        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredFailedScan));
        Assert.Equal(1, enforce.Resolved(StorageFinding.ExpiredDeletedRecord));
        FileRecord retained = (await LoadRecordAsync(failed.Id))!;
        Assert.Equal(FileRecordStatus.Deleted, retained.Status);
        Assert.Equal(FileStorageState.Deleted, retained.StorageState);
        Assert.False(File.Exists(QuarantinePath(failed.Id)));
        Assert.Equal(0, await GetChargedBytesAsync(ownerId));
        Assert.True(await HasAuditAsync(failed.Id, AuditEventType.FailedScanRetentionDeleted));
        Assert.Null(await LoadRecordAsync(deleted.Id));
        Assert.True(await HasAuditAsync(deleted.Id, AuditEventType.DeletedRecordPurged));
        Assert.NotNull(await LoadRecordAsync(infectedDeleted.Id));

        StorageMaintenanceReport again = await RunMaintenanceAsync("Enforce", retention);
        Assert.Equal(0, again.TotalResolved);
    }

    private static FileRecord NewRecord(
        Guid ownerId,
        FileRecordStatus status,
        FileStorageState storageState,
        DateTimeOffset timestamp)
    {
        Guid fileId = Guid.NewGuid();
        return new FileRecord
        {
            Id = fileId,
            OwnerId = ownerId,
            OriginalFileName = "retention.pdf",
            StorageName = $"{fileId:N}.quarantine",
            StorageState = storageState,
            SizeBytes = 16,
            Sha256 = new string('a', 64),
            DetectedMediaType = "application/pdf",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = status,
            CreatedAtUtc = timestamp,
            UpdatedAtUtc = timestamp
        };
    }

    private async Task<StorageMaintenanceReport> RunMaintenanceAsync(
        string mode,
        IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["StorageMaintenance:Mode"] = mode,
            ["StorageMaintenance:MinimumAgeMinutes"] = "15"
        };
        foreach ((string key, string? value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        using WebApplicationFactory<Program> maintenanceFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings)));
        await using AsyncServiceScope scope = maintenanceFactory.Services.CreateAsyncScope();
        var runner = scope.ServiceProvider.GetRequiredService<StorageMaintenanceRunner>();
        return await runner.RunAsync(CancellationToken.None);
    }

    private WebApplicationFactory<Program> WithInterceptor(IInterceptor interceptor) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<FileSentryDbContext>(options =>
                options.AddInterceptors(interceptor))));

    private static HttpClient CreateClient(WebApplicationFactory<Program> source) =>
        source.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

    private async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid ownerId)
    {
        using var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(TestFileContent.Pdf());
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        multipart.Add(fileContent, "file", "smoke.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files")
        {
            Content = multipart
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(ownerId));
        HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private string QuarantinePath(Guid fileId) =>
        Path.Combine(factory.QuarantineRootPath, $"{fileId:N}.quarantine");

    private async Task<Guid> CreateOwnerAsync()
    {
        Guid ownerId = Guid.NewGuid();
        string email = $"maintenance-{ownerId:N}@example.com";
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.Users.Add(new ApplicationUser
        {
            Id = ownerId,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();
        return ownerId;
    }

    private string CreateToken(Guid ownerId)
    {
        var token = new JwtSecurityToken(
            factory.Issuer,
            factory.Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, ownerId.ToString())],
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(factory.SigningKey)),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task<long> GetChargedBytesAsync(Guid ownerId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<StorageQuotaService>()
            .GetChargedBytesAsync(ownerId, default);
    }

    private async Task<FileRecord?> LoadRecordAsync(Guid fileId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(record => record.Id == fileId);
    }

    private async Task<bool> HasAuditAsync(Guid fileId, AuditEventType eventType)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<FileSentryDbContext>()
            .AuditEvents
            .AsNoTracking()
            .AnyAsync(auditEvent => auditEvent.FileRecordId == fileId
                && auditEvent.EventType == eventType);
    }

    // Fails the first upload commit after it has really been committed, simulating a lost
    // commit acknowledgement.
    private sealed class CommittedFaultInterceptor(Func<Guid, Task> afterCommit)
        : DbTransactionInterceptor
    {
        private int _fired;

        public Guid? FileId { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            FileRecord? record = eventData.Context?.ChangeTracker
                .Entries<FileRecord>()
                .Select(entry => entry.Entity)
                .FirstOrDefault();
            if (record is null || Interlocked.Exchange(ref _fired, 1) != 0)
            {
                return;
            }

            FileId = record.Id;
            await afterCommit(record.Id);
            throw new TimeoutException("Simulated lost commit acknowledgement.");
        }
    }
}
