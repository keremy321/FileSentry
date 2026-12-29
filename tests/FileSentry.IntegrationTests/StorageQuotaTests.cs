using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using FileSentry.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class StorageQuotaTests(AuthenticationApiFactory factory)
{
    private const string QuotaExceededCode = "STORAGE_QUOTA_EXCEEDED";

    [Fact]
    public async Task Upload_UnderQuota_IsAcceptedAndCharged()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 1000));
        using HttpClient client = CreateClient(quotaFactory);

        try
        {
            HttpResponseMessage response = await UploadAsync(client, CreateToken(ownerId), SizedPdf(300));

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(300, await GetChargedBytesAsync(ownerId));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task Upload_ExactlyFillingQuota_IsAccepted_AndNextByteIsRejected()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 600));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);

        try
        {
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(300))).StatusCode);
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(300))).StatusCode);
            Assert.Equal(600, await GetChargedBytesAsync(ownerId));

            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(16)));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task Upload_ExceedingRemainingQuota_IsRejectedByAuthoritativeCheck()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 600));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);

        try
        {
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(300))).StatusCode);

            // 300 bytes remain, so the unlocked pre-check passes and the locked check rejects.
            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(301)));
            Assert.Equal(300, await GetChargedBytesAsync(ownerId));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task Upload_SingleFileLargerThanQuota_IsRejectedWithoutSideEffects()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 100));
        using HttpClient client = CreateClient(quotaFactory);

        HttpResponseMessage response = await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
            UploadAsync(client, CreateToken(ownerId), SizedPdf(200)));

        using JsonDocument problem = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        Assert.Equal(409, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Storage quota exceeded", problem.RootElement.GetProperty("title").GetString());
        string body = problem.RootElement.GetRawText();
        Assert.DoesNotContain(ownerId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("quota-test.pdf", body, StringComparison.Ordinal);
        Assert.Equal(0, await GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task ConcurrentUploads_ForLastSlots_NeverExceedQuota()
    {
        const int uploadSize = 400;
        const int fittingUploads = 3;
        const int parallelUploads = 10;
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> overrideFactory = WithOverrides(
            (ownerId, uploadSize * fittingUploads));
        // All uploads must reach the quota check, not the limit on concurrent uploads.
        using WebApplicationFactory<Program> quotaFactory = overrideFactory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "UploadLimits:MaximumConcurrentPerOwner",
                parallelUploads.ToString()));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);
        HashSet<string> tempBefore = ExistingFiles(factory.TempRootPath);

        try
        {
            using var start = new SemaphoreSlim(0, parallelUploads);
            Task<HttpResponseMessage>[] uploads = Enumerable.Range(0, parallelUploads)
                .Select(async _ =>
                {
                    await start.WaitAsync();
                    return await UploadAsync(client, token, SizedPdf(uploadSize));
                })
                .ToArray();
            start.Release(parallelUploads);
            HttpResponseMessage[] responses = await Task.WhenAll(uploads);

            Assert.Equal(
                fittingUploads,
                responses.Count(response => response.StatusCode == HttpStatusCode.Accepted));
            foreach (HttpResponseMessage rejected in responses.Where(response =>
                         response.StatusCode != HttpStatusCode.Accepted))
            {
                await AssertQuotaProblemAsync(rejected);
            }

            Assert.Equal(uploadSize * fittingUploads, await GetChargedBytesAsync(ownerId));
            List<FileRecord> records = await LoadOwnerRecordsAsync(ownerId);
            Assert.Equal(fittingUploads, records.Count);
            Assert.All(records, record => Assert.True(File.Exists(
                Path.Combine(factory.QuarantineRootPath, record.StorageName))));
            Assert.Equal(tempBefore, ExistingFiles(factory.TempRootPath));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task DifferentOwners_HaveIndependentQuotas()
    {
        Guid fullOwnerId = await CreateOwnerAsync();
        Guid otherOwnerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides(
            (fullOwnerId, 500),
            (otherOwnerId, 500));
        using HttpClient client = CreateClient(quotaFactory);

        try
        {
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, CreateToken(fullOwnerId), SizedPdf(500))).StatusCode);
            await AssertRejectedWithoutSideEffectsAsync(fullOwnerId, () =>
                UploadAsync(client, CreateToken(fullOwnerId), SizedPdf(16)));

            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, CreateToken(otherOwnerId), SizedPdf(500))).StatusCode);
            Assert.Equal(500, await GetChargedBytesAsync(fullOwnerId));
            Assert.Equal(500, await GetChargedBytesAsync(otherOwnerId));
        }
        finally
        {
            await DeleteOwnerFilesAsync(fullOwnerId);
            await DeleteOwnerFilesAsync(otherOwnerId);
        }
    }

    [Fact]
    public async Task Delete_FreesQuota()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 500));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);

        try
        {
            FileUploadResponse upload = await ReadUploadAsync(
                await UploadAsync(client, token, SizedPdf(500)));
            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(16)));

            using var delete = new HttpRequestMessage(
                HttpMethod.Delete,
                $"/api/v1/files/{upload.FileId}");
            delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delete)).StatusCode);
            Assert.Equal(0, await GetChargedBytesAsync(ownerId));

            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(500))).StatusCode);
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task InfectedFileWithRemovedBytes_FreesQuota()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 500));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);

        try
        {
            FileUploadResponse upload = await ReadUploadAsync(
                await UploadAsync(client, token, SizedPdf(500)));
            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(16)));

            await CompleteScanAsync(
                upload.FileId,
                ClamAvScanResult.Infected("Quota-Test-Signature"));

            FileRecord record = await LoadRecordAsync(upload.FileId);
            Assert.Equal(FileRecordStatus.Infected, record.Status);
            Assert.Equal(FileStorageState.Deleted, record.StorageState);
            Assert.False(File.Exists(Path.Combine(factory.QuarantineRootPath, record.StorageName)));
            Assert.Equal(0, await GetChargedBytesAsync(ownerId));
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(500))).StatusCode);
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task RetryExhaustedScanFailure_StillCountsTowardQuota()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 500));
        using HttpClient client = CreateClient(quotaFactory);
        string token = CreateToken(ownerId);

        try
        {
            FileUploadResponse upload = await ReadUploadAsync(
                await UploadAsync(client, token, SizedPdf(400)));

            await CompleteScanAsync(
                upload.FileId,
                ClamAvScanResult.Failed(ScanFailureCode.Timeout, isRetryable: true),
                maximumAttempts: 1);

            FileRecord record = await LoadRecordAsync(upload.FileId);
            Assert.Equal(FileRecordStatus.ScanFailed, record.Status);
            Assert.Equal(FileStorageState.Quarantine, record.StorageState);
            Assert.Null(record.NextScanAttemptAtUtc);
            Assert.True(File.Exists(Path.Combine(factory.QuarantineRootPath, record.StorageName)));
            Assert.Equal(400, await GetChargedBytesAsync(ownerId));
            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(101)));
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(100))).StatusCode);
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task ChargedUsage_CountsOnlyRecordsWithRetainedBytes()
    {
        Guid ownerId = await CreateOwnerAsync();
        Guid otherOwnerId = await CreateOwnerAsync();
        (FileRecordStatus Status, FileStorageState StorageState, long SizeBytes)[] records =
        [
            (FileRecordStatus.PendingScan, FileStorageState.Quarantine, 1),
            (FileRecordStatus.Scanning, FileStorageState.Quarantine, 2),
            (FileRecordStatus.Clean, FileStorageState.Clean, 4),
            (FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 8),
            (FileRecordStatus.Infected, FileStorageState.Quarantine, 16),
            (FileRecordStatus.Infected, FileStorageState.Deleted, 32),
            (FileRecordStatus.Deleted, FileStorageState.Deleted, 64)
        ];

        try
        {
            using (IServiceScope scope = factory.Services.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
                foreach ((FileRecordStatus status, FileStorageState storageState, long sizeBytes) in records)
                {
                    dbContext.FileRecords.Add(CreateRecord(ownerId, status, storageState, sizeBytes));
                }

                dbContext.FileRecords.Add(CreateRecord(
                    otherOwnerId,
                    FileRecordStatus.Clean,
                    FileStorageState.Clean,
                    128));
                await dbContext.SaveChangesAsync();
            }

            Assert.Equal(1 + 2 + 4 + 8 + 16, await GetChargedBytesAsync(ownerId));
            using HttpClient client = CreateClient(factory);
            Assert.Equal(
                $$"""{"usedBytes":31,"limitBytes":{{StorageQuotaOptions.DefaultQuotaBytes}},"availableBytes":{{StorageQuotaOptions.DefaultQuotaBytes - 31}}}""",
                await GetUsageJsonAsync(client, CreateToken(ownerId)));
            Assert.Equal(128, await GetChargedBytesAsync(otherOwnerId));
            Assert.Equal(0, await GetChargedBytesAsync(Guid.NewGuid()));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
            await DeleteOwnerFilesAsync(otherOwnerId);
        }
    }

    [Fact]
    public async Task LoweredQuota_KeepsExistingFilesButRejectsNewUploadsUntilUsageFalls()
    {
        Guid ownerId = await CreateOwnerAsync();
        string token = CreateToken(ownerId);

        try
        {
            FileUploadResponse upload;
            using (WebApplicationFactory<Program> generousFactory = WithOverrides((ownerId, 1000)))
            using (HttpClient generousClient = CreateClient(generousFactory))
            {
                upload = await ReadUploadAsync(
                    await UploadAsync(generousClient, token, SizedPdf(500)));
            }

            using WebApplicationFactory<Program> loweredFactory = WithOverrides((ownerId, 300));
            using HttpClient client = CreateClient(loweredFactory);
            await AssertRejectedWithoutSideEffectsAsync(ownerId, () =>
                UploadAsync(client, token, SizedPdf(16)));
            Assert.Equal(
                """{"usedBytes":500,"limitBytes":300,"availableBytes":0}""",
                await GetUsageJsonAsync(client, token));

            using var get = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{upload.FileId}");
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage metadata = await client.SendAsync(get);
            Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
            FileRecord retained = await LoadRecordAsync(upload.FileId);
            Assert.Equal(FileStorageState.Quarantine, retained.StorageState);
            Assert.True(File.Exists(Path.Combine(factory.QuarantineRootPath, retained.StorageName)));

            using var delete = new HttpRequestMessage(
                HttpMethod.Delete,
                $"/api/v1/files/{upload.FileId}");
            delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delete)).StatusCode);
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await UploadAsync(client, token, SizedPdf(300))).StatusCode);
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Fact]
    public async Task ServiceApiKeyIdentity_UsesItsOwnerOverride()
    {
        long existingUsage = await GetChargedBytesAsync(factory.ServiceId);
        using WebApplicationFactory<Program> quotaFactory = WithOverrides(
            (factory.ServiceId, existingUsage + 1000));
        using HttpClient client = CreateClient(quotaFactory);
        var createdFileIds = new List<Guid>();

        try
        {
            HttpResponseMessage accepted = await UploadWithApiKeyAsync(client, SizedPdf(600));
            createdFileIds.Add((await ReadUploadAsync(accepted)).FileId);

            await AssertRejectedWithoutSideEffectsAsync(factory.ServiceId, () =>
                UploadWithApiKeyAsync(client, SizedPdf(401)));
            Assert.Equal(existingUsage + 600, await GetChargedBytesAsync(factory.ServiceId));
        }
        finally
        {
            foreach (Guid fileId in createdFileIds)
            {
                await DeleteFileAsync(factory.ServiceId, fileId);
            }
        }
    }

    [Fact]
    public async Task SdkClient_ReceivesQuotaErrorCode()
    {
        long existingUsage = await GetChargedBytesAsync(factory.ServiceId);
        using WebApplicationFactory<Program> quotaFactory = WithOverrides(
            (factory.ServiceId, existingUsage + 100));
        using HttpClient httpClient = CreateClient(quotaFactory);
        using var client = new FileSentryClient(httpClient, new FileSentryClientOptions
        {
            BaseAddress = httpClient.BaseAddress!,
            ApiKey = factory.ServiceApiKey
        });
        using var content = new MemoryStream(SizedPdf(200));

        FileSentryApiException exception = await Assert.ThrowsAsync<FileSentryApiException>(() =>
            client.UploadAsync(content, "sdk-quota.pdf"));

        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
        Assert.Equal(QuotaExceededCode, exception.Code);
        Assert.Equal(existingUsage, await GetChargedBytesAsync(factory.ServiceId));
    }

    [Fact]
    public async Task Ingestion_WaitsForOwnerLock_AndCancellationLeavesNoCharge()
    {
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, 1000));
        HashSet<string> tempBefore = ExistingFiles(factory.TempRootPath);
        HashSet<string> quarantineBefore = ExistingFiles(factory.QuarantineRootPath);

        try
        {
            using (IServiceScope lockScope = factory.Services.CreateScope())
            {
                var lockContext = lockScope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
                await using IDbContextTransaction lockTransaction =
                    await lockContext.Database.BeginTransactionAsync();
                await HoldOwnerLockAsync(lockContext, ownerId);

                using var cancellationSource = new CancellationTokenSource();
                Task<FileUploadResponse> blocked = IngestDirectlyAsync(
                    quotaFactory,
                    ownerId,
                    SizedPdf(300),
                    cancellationSource.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                Assert.False(blocked.IsCompleted);

                await cancellationSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
                await lockTransaction.RollbackAsync();
            }

            Assert.Equal(0, await GetChargedBytesAsync(ownerId));
            Assert.Empty(await LoadOwnerRecordsAsync(ownerId));
            Assert.Equal(tempBefore, ExistingFiles(factory.TempRootPath));
            Assert.Equal(quarantineBefore, ExistingFiles(factory.QuarantineRootPath));

            using (IServiceScope lockScope = factory.Services.CreateScope())
            {
                var lockContext = lockScope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
                await using IDbContextTransaction lockTransaction =
                    await lockContext.Database.BeginTransactionAsync();
                await HoldOwnerLockAsync(lockContext, ownerId);

                Task<FileUploadResponse> waiting = IngestDirectlyAsync(
                    quotaFactory,
                    ownerId,
                    SizedPdf(300),
                    CancellationToken.None);
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                Assert.False(waiting.IsCompleted);

                await lockTransaction.CommitAsync();
                FileUploadResponse accepted = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(300, accepted.SizeBytes);
            }

            Assert.Equal(300, await GetChargedBytesAsync(ownerId));
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ingestion_SumsUsageOnlyAfterLockIsGranted(bool lockHolderCommits)
    {
        const long quotaBytes = 1000;
        const long competingBytes = 800;
        const int uploadBytes = 300;
        Guid ownerId = await CreateOwnerAsync();
        using WebApplicationFactory<Program> quotaFactory = WithOverrides((ownerId, quotaBytes));
        HashSet<string> quarantineBefore = ExistingFiles(factory.QuarantineRootPath);

        try
        {
            using IServiceScope lockScope = factory.Services.CreateScope();
            var lockContext = lockScope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            await using IDbContextTransaction lockTransaction =
                await lockContext.Database.BeginTransactionAsync();
            await HoldOwnerLockAsync(lockContext, ownerId);

            Task<FileUploadResponse> waiting = IngestDirectlyAsync(
                quotaFactory,
                ownerId,
                SizedPdf(uploadBytes),
                CancellationToken.None);
            await WaitUntilOwnerLockIsAwaitedAsync(ownerId);

            // Usage is changed only after the competing upload is provably blocked on the lock, so
            // a usage read taken before the lock was granted would miss these bytes.
            lockContext.FileRecords.Add(CreateRecord(
                ownerId,
                FileRecordStatus.Clean,
                FileStorageState.Clean,
                competingBytes));
            await lockContext.SaveChangesAsync();

            if (lockHolderCommits)
            {
                await lockTransaction.CommitAsync();
                FileIngestionException exception = await Assert.ThrowsAsync<FileIngestionException>(
                    () => waiting.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Equal(QuotaExceededCode, exception.Code);
                Assert.Equal(competingBytes, await GetChargedBytesAsync(ownerId));
                Assert.Single(await LoadOwnerRecordsAsync(ownerId));
                Assert.Equal(quarantineBefore, ExistingFiles(factory.QuarantineRootPath));
            }
            else
            {
                await lockTransaction.RollbackAsync();
                FileUploadResponse accepted = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(uploadBytes, accepted.SizeBytes);
                Assert.Equal(uploadBytes, await GetChargedBytesAsync(ownerId));
            }
        }
        finally
        {
            await DeleteOwnerFilesAsync(ownerId);
        }
    }

    private async Task WaitUntilOwnerLockIsAwaitedAsync(Guid ownerId)
    {
        ulong key = unchecked((ulong)StorageQuotaPolicy.GetOwnerLockKey(ownerId));
        long classId = (long)(key >> 32);
        long objectId = (long)(key & 0xFFFFFFFF);
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (true)
        {
            long waiters = await dbContext.Database
                .SqlQuery<long>($"""
                    SELECT count(*) AS "Value"
                    FROM pg_locks
                    WHERE locktype = 'advisory'
                      AND NOT granted
                      AND classid::bigint = {classId}
                      AND objid::bigint = {objectId}
                      AND objsubid = 1
                    """)
                .SingleAsync(timeout.Token);
            if (waiters > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private static async Task HoldOwnerLockAsync(FileSentryDbContext dbContext, Guid ownerId)
    {
        long lockKey = StorageQuotaPolicy.GetOwnerLockKey(ownerId);
        await dbContext.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({lockKey})");
    }

    private static async Task<FileUploadResponse> IngestDirectlyAsync(
        WebApplicationFactory<Program> quotaFactory,
        Guid ownerId,
        byte[] content,
        CancellationToken cancellationToken)
    {
        using var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        multipart.Add(fileContent, "file", "quota-test.pdf");
        byte[] requestBytes = await multipart.ReadAsByteArrayAsync(CancellationToken.None);
        string contentType = multipart.Headers.ContentType!.ToString();
        await using var requestBody = new MemoryStream(requestBytes);
        using IServiceScope scope = quotaFactory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<FileIngestionService>();
        return await service.IngestAsync(
            requestBody,
            contentType,
            ownerId,
            Guid.NewGuid().ToString("N"),
            cancellationToken);
    }

    private async Task CompleteScanAsync(
        Guid fileRecordId,
        ClamAvScanResult result,
        int maximumAttempts = 3)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();

        // Simulate the worker claim for this specific record so unrelated pending records in
        // the shared test database are never claimed by this test.
        FileRecord record = await dbContext.FileRecords.SingleAsync(candidate =>
            candidate.Id == fileRecordId);
        Assert.Equal(FileRecordStatus.PendingScan, record.Status);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid attemptId = Guid.NewGuid();
        record.Status = FileRecordStatus.Scanning;
        record.ScanAttemptCount++;
        record.ActiveScanAttemptId = attemptId;
        record.ScanningStartedAtUtc = now;
        record.UpdatedAtUtc = now;
        dbContext.ScanAttempts.Add(new ScanAttempt
        {
            Id = attemptId,
            FileRecordId = record.Id,
            AttemptNumber = record.ScanAttemptCount,
            StartedAtUtc = now,
            Result = ScanAttemptResult.InProgress
        });
        await dbContext.SaveChangesAsync();
        var job = new FileScanJob(
            record.Id,
            attemptId,
            record.ScanAttemptCount,
            record.StorageName,
            record.SizeBytes,
            record.CorrelationId ?? Guid.NewGuid().ToString("N"));

        var workflow = new FileScanWorkflowService(
            dbContext,
            scope.ServiceProvider.GetRequiredService<StoragePathProvider>(),
            scope.ServiceProvider.GetRequiredService<StorageIdentityGate>(),
            scope.ServiceProvider.GetRequiredService<StorageCapacityGuard>(),
            scope.ServiceProvider.GetRequiredService<AuditEventWriter>(),
            scope.ServiceProvider.GetRequiredService<FileFormatValidator>(),
            Options.Create(new ScannerWorkerOptions
            {
                Enabled = false,
                MaximumAttempts = maximumAttempts,
                InitialRetryDelaySeconds = 5,
                MaximumRetryDelaySeconds = 60,
                StuckJobTimeoutSeconds = 120,
                PollingIntervalMilliseconds = 100
            }),
            TimeProvider.System,
            NullLogger<FileScanWorkflowService>.Instance);
        Assert.True(await workflow.CompleteAndFinalizeAsync(job, result, default));
    }

    private async Task<HttpResponseMessage> AssertRejectedWithoutSideEffectsAsync(
        Guid ownerId,
        Func<Task<HttpResponseMessage>> upload)
    {
        HashSet<string> tempBefore = ExistingFiles(factory.TempRootPath);
        HashSet<string> quarantineBefore = ExistingFiles(factory.QuarantineRootPath);
        List<Guid> recordsBefore = (await LoadOwnerRecordsAsync(ownerId))
            .Select(record => record.Id)
            .ToList();
        long chargedBefore = await GetChargedBytesAsync(ownerId);

        HttpResponseMessage response = await upload();

        await AssertQuotaProblemAsync(response);
        Assert.Equal(tempBefore, ExistingFiles(factory.TempRootPath));
        Assert.Equal(quarantineBefore, ExistingFiles(factory.QuarantineRootPath));
        Assert.Equal(
            recordsBefore,
            (await LoadOwnerRecordsAsync(ownerId)).Select(record => record.Id).ToList());
        Assert.Equal(chargedBefore, await GetChargedBytesAsync(ownerId));
        return response;
    }

    private static async Task AssertQuotaProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        Assert.Equal(QuotaExceededCode, problem.RootElement.GetProperty("code").GetString());
    }

    private WebApplicationFactory<Program> WithOverrides(params (Guid OwnerId, long QuotaBytes)[] overrides) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(overrides.ToDictionary(
                    entry => $"StorageQuota:OwnerOverrides:{entry.OwnerId}",
                    entry => (string?)entry.QuotaBytes.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)))));

    private static HttpClient CreateClient(WebApplicationFactory<Program> quotaFactory) =>
        quotaFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

    private async Task<Guid> CreateOwnerAsync()
    {
        Guid ownerId = Guid.NewGuid();
        string email = $"quota-{ownerId:N}@example.com";
        using IServiceScope scope = factory.Services.CreateScope();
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

    private static Task<HttpResponseMessage> UploadAsync(
        HttpClient client,
        string token,
        byte[] content) =>
        SendUploadAsync(client, content, request =>
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token));

    private Task<HttpResponseMessage> UploadWithApiKeyAsync(HttpClient client, byte[] content) =>
        SendUploadAsync(client, content, request =>
            request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, factory.ServiceApiKey));

    private static async Task<HttpResponseMessage> SendUploadAsync(
        HttpClient client,
        byte[] content,
        Action<HttpRequestMessage> authenticate)
    {
        using var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        multipart.Add(fileContent, "file", "quota-test.pdf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files")
        {
            Content = multipart
        };
        authenticate(request);
        HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static async Task<FileUploadResponse> ReadUploadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<FileUploadResponse>()
            ?? throw new InvalidOperationException("Upload response was empty.");
    }

    // Produces a structurally valid PDF of exactly the requested size.
    private static byte[] SizedPdf(int sizeBytes)
    {
        byte[] header = "%PDF-1.4\n"u8.ToArray();
        byte[] trailer = "\n%%EOF\n"u8.ToArray();
        if (sizeBytes < header.Length + trailer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        }

        byte[] content = new byte[sizeBytes];
        content.AsSpan().Fill((byte)' ');
        header.CopyTo(content, 0);
        trailer.CopyTo(content, sizeBytes - trailer.Length);
        return content;
    }

    private static async Task<string> GetUsageJsonAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/files/usage");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<long> GetChargedBytesAsync(Guid ownerId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var quotaService = scope.ServiceProvider.GetRequiredService<StorageQuotaService>();
        return await quotaService.GetChargedBytesAsync(ownerId, default);
    }

    private async Task<List<FileRecord>> LoadOwnerRecordsAsync(Guid ownerId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        return await dbContext.FileRecords
            .AsNoTracking()
            .Where(record => record.OwnerId == ownerId)
            .OrderBy(record => record.Id)
            .ToListAsync();
    }

    private async Task<FileRecord> LoadRecordAsync(Guid fileRecordId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        return await dbContext.FileRecords
            .AsNoTracking()
            .SingleAsync(record => record.Id == fileRecordId);
    }

    // Uploaded test records are deleted so later tests in the shared collection never see
    // them as pending scan work.
    private async Task DeleteOwnerFilesAsync(Guid ownerId)
    {
        foreach (FileRecord record in await LoadOwnerRecordsAsync(ownerId))
        {
            if (record.Status != FileRecordStatus.Deleted)
            {
                await DeleteFileAsync(ownerId, record.Id);
            }
        }
    }

    private async Task DeleteFileAsync(Guid ownerId, Guid fileId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var accessService = scope.ServiceProvider.GetRequiredService<FileAccessService>();
        await accessService.DeleteAsync(ownerId, fileId, Guid.NewGuid().ToString("N"), default);
    }

    private static FileRecord CreateRecord(
        Guid ownerId,
        FileRecordStatus status,
        FileStorageState storageState,
        long sizeBytes)
    {
        Guid fileId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new FileRecord
        {
            Id = fileId,
            OwnerId = ownerId,
            OriginalFileName = "usage.pdf",
            StorageName = $"{fileId:N}.quarantine",
            StorageState = storageState,
            SizeBytes = sizeBytes,
            Sha256 = Convert.ToHexString(SHA256.HashData(fileId.ToByteArray())).ToLowerInvariant(),
            DetectedMediaType = "application/pdf",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = status,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    private static HashSet<string> ExistingFiles(string path) =>
        Directory.Exists(path)
            ? StorageMaintenanceTestContext.StoredFiles(path)
                .Select(filePath => Path.GetFileName(filePath)
                    ?? throw new InvalidOperationException("Storage file name was empty."))
                .ToHashSet(StringComparer.Ordinal)
            : [];
}
