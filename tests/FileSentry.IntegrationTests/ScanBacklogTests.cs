using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The limit on files that wait for a scan result, against real PostgreSQL. The scanner worker is
// off, as if it were stuck; tests that need progress finish single scans themselves.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ScanBacklogTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private const string BacklogFullCode = "SCAN_BACKLOG_FULL";

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ------------------------------------------------------------------ enforcement at the commit

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManyOwnersAndProcesses_NeverExceedTheLimit_ThroughTheDatabaseLock(bool withTotalCap)
    {
        // Three hosts share the database but not their places for uploads in progress. Each one
        // admits two uploads for the last two places, so only the check at the commit can hold.
        const int limit = 5;
        await SeedOneOfEachStateAsync();
        Assert.Equal(3, await CountBacklogAsync());
        Guid[] owners = await CreateOwnersAsync(6);
        WebApplicationFactory<Program>[] hosts = [.. Enumerable.Range(0, 3).Select(_ => CreateHost(
            limit,
            withTotalCap ? new() { ["StorageCapacity:MaximumTotalBytes"] = (500 * MiB).ToString() } : null))];
        HttpClient[] clients = [.. hosts.Select(host => _context.CreateClient(host))];
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent[] contents = [.. owners.Select(_ => body.ToGatedContent(body.FileStart + 1))];
        await using DatabaseSession holder = await _context.OpenSessionAsync();

        try
        {
            Task<HttpResponseMessage>[] uploads = [.. owners.Select((owner, index) =>
                StartUploadAsync(clients[index % clients.Length], owner, contents[index]))];
            await WaitUntilAsync(
                () => ListNames(factory.TempRootPath).Count == owners.Length,
                "every upload was admitted");
            await holder.BeginAsync();
            await holder.ExecuteAsync(
                "SELECT pg_advisory_xact_lock(@key)",
                ("key", StorageLockKeys.ScanBacklogKey));
            foreach (GatedContent content in contents)
            {
                content.Release();
            }

            // The backlog lock is the last one, so everything else is done when an upload waits for
            // it. With the total cap, the others still wait for that lock.
            int expectedWaiters = withTotalCap ? 1 : owners.Length;
            await WaitForWaitersAsync(
                StorageLockKeys.ScanBacklogKey,
                expectedWaiters,
                unless: Task.WhenAll(uploads));
            Assert.InRange(await CountBacklogAsync(), 0, limit);
            if (withTotalCap)
            {
                await WaitForWaitersAsync(StorageLockKeys.TotalCapacityKey, owners.Length - 1);
            }

            foreach (Guid owner in owners)
            {
                Assert.Equal(1, await _context.CountAdvisoryLocksAsync(
                    StorageQuotaPolicy.GetOwnerLockKey(owner),
                    granted: true));
            }

            HashSet<string> stored = ListNames(factory.QuarantineRootPath);
            Assert.Equal(expectedWaiters, stored.Count);
            foreach (string name in stored)
            {
                Assert.True(StoragePathProvider.TryParseStorageName(name, out Guid fileId));
                Assert.Equal(1, await _context.CountAdvisoryLocksAsync(
                    StorageLockKeys.GetFileKey(fileId),
                    granted: true));
            }

            await holder.CommitAsync();
            HttpResponseMessage[] responses = await Task.WhenAll(uploads).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(limit, await CountBacklogAsync());
            Assert.Equal(2, await AssertAcceptedOrFullAsync(responses));
            Assert.Equal(2, ListNames(factory.QuarantineRootPath).Count);
            Assert.Empty(ListNames(factory.TempRootPath));
            Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.ScanBacklogKey));
            Assert.All(hosts, AssertEverythingReleased);
        }
        finally
        {
            foreach (GatedContent content in contents)
            {
                content.Release();
            }

            await holder.RollbackAsync();
            await DisposeAsync(clients, hosts);
        }
    }

    // All limits together, while files are finished and deleted. A deadlock would end one of the
    // uploads with a 500.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AllLimitsTogether_HoldUnderLoad_WithoutADeadlock(int hostCount)
    {
        const int limit = 6;
        const int size = (int)MiB;
        const long cap = 45 * MiB;
        const long ownerQuota = 10 * MiB;
        var probe = new LimitedDisk(factory.StorageRootPath, capacity: 150 * MiB);
        WebApplicationFactory<Program>[] hosts = [.. Enumerable.Range(0, hostCount).Select(_ => CreateHost(
            limit,
            new()
            {
                ["StorageCapacity:MinimumFreeBytes"] = (100 * MiB).ToString(),
                ["StorageCapacity:MaximumTotalBytes"] = cap.ToString(),
                ["StorageQuota:DefaultOwnerQuotaBytes"] = ownerQuota.ToString()
            },
            services => services.AddSingleton<IStorageSpaceProbe>(probe)))];
        HttpClient[] clients = [.. hosts.Select(host => _context.CreateClient(host))];
        Guid[] owners = await CreateOwnersAsync(6);
        byte[] pdf = SizedPdf(size);
        var statuses = new ConcurrentBag<HttpStatusCode>();
        using var uploadsDone = new CancellationTokenSource();
        int largestBacklog = 0;

        try
        {
            Task work = Task.Run(async () =>
            {
                while (!uploadsDone.IsCancellationRequested)
                {
                    largestBacklog = Math.Max(largestBacklog, await CountBacklogAsync());
                    // Files are finished only after the backlog was full once.
                    if (statuses.Contains(HttpStatusCode.ServiceUnavailable))
                    {
                        await ScanNextCleanAsync(hosts[0]);
                    }
                }
            });
            await Task.WhenAll(owners.SelectMany((owner, ownerIndex) => Enumerable.Range(0, 3).Select(async lane =>
            {
                HttpClient client = clients[(ownerIndex + lane) % clients.Length];
                for (int round = 0; round < 20; round++)
                {
                    HttpResponseMessage response = await _context.UploadAsync(client, owner, pdf);
                    statuses.Add(response.StatusCode);
                    string text = await response.Content.ReadAsStringAsync();
                    if (response.StatusCode == HttpStatusCode.Accepted && round % 2 == 0)
                    {
                        using JsonDocument accepted = JsonDocument.Parse(text);
                        HttpResponseMessage deleted = await _context.SendAsync(
                            client,
                            HttpMethod.Delete,
                            $"/api/v1/files/{accepted.RootElement.GetProperty("fileId").GetGuid()}",
                            owner);
                        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
                    }
                }
            }))).WaitAsync(TimeSpan.FromMinutes(3));
            await uploadsDone.CancelAsync();
            await work;

            Assert.InRange(largestBacklog, 1, limit);
            Assert.All(statuses, status => Assert.Contains(status, new[]
            {
                HttpStatusCode.Accepted,
                HttpStatusCode.Conflict,
                HttpStatusCode.InsufficientStorage,
                HttpStatusCode.ServiceUnavailable
            }));
            Assert.Contains(HttpStatusCode.Accepted, statuses);
            Assert.Contains(HttpStatusCode.ServiceUnavailable, statuses);
            long totalBytes = 0;
            foreach (Guid owner in owners)
            {
                long charged = await _context.GetChargedBytesAsync(owner);
                Assert.InRange(charged, 0, ownerQuota);
                totalBytes += charged;
            }

            Assert.InRange(totalBytes, 0, cap);
            Assert.True(probe.Read(factory.TempRootPath).AvailableBytes >= 100 * MiB);
            Assert.Empty(ListNames(factory.TempRootPath));
            Assert.All(hosts, AssertEverythingReleased);
        }
        finally
        {
            await uploadsDone.CancelAsync();
            await DisposeAsync(clients, hosts);
        }
    }

    // ------------------------------------------------------------------ before the body is read

    [Fact]
    public async Task FullBacklog_RejectsBeforeTheBodyIsRead_WhileOtherRequestsWork_AndRecoversWithoutARestart()
    {
        using WebApplicationFactory<Program> host = CreateHost(limit: 2);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid otherOwner = await _context.CreateOwnerAsync();
        Guid scanned = await UploadAcceptedAsync(client, ownerId);
        Assert.True(await ScanNextCleanAsync(host));
        Guid first = await UploadAcceptedAsync(client, ownerId);
        await UploadAcceptedAsync(client, ownerId);

        // The rest of this body is never sent, so a response proves it was not awaited.
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent unread = body.ToGatedContent(body.FileStart + 1);
        try
        {
            await AssertBacklogProblemAsync(
                await StartUploadAsync(client, otherOwner, unread).WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            unread.Release();
        }

        Assert.Empty(ListNames(factory.TempRootPath));
        AssertEverythingReleased(host);
        Assert.Equal(HttpStatusCode.OK, await SendStatusAsync(client, HttpMethod.Get, "/api/v1/files", ownerId));
        Assert.Equal(
            HttpStatusCode.OK,
            await SendStatusAsync(client, HttpMethod.Get, $"/api/v1/files/{scanned}/download", ownerId));

        // Deleting a waiting file frees its place, and so does a finished scan.
        Assert.Equal(
            HttpStatusCode.NoContent,
            await SendStatusAsync(client, HttpMethod.Delete, $"/api/v1/files/{first}", ownerId));
        await UploadAcceptedAsync(client, otherOwner);
        await AssertBacklogProblemAsync(await _context.UploadAsync(client, otherOwner, SizedPdf(4096)));
        Assert.True(await ScanNextCleanAsync(host));
        await UploadAcceptedAsync(client, otherOwner);
    }

    [Fact]
    public async Task UploadsInProgress_TakeThePlaces_SoNoFurtherBodyIsRead()
    {
        using WebApplicationFactory<Program> host = CreateHost(limit: 2);
        using HttpClient client = _context.CreateClient(host);
        Guid[] owners = await CreateOwnersAsync(3);
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent[] contents = [.. owners.Take(2).Select(_ => body.ToGatedContent(body.FileStart + 1))];
        Task<HttpResponseMessage>[] uploads =
            [.. contents.Select((content, index) => StartUploadAsync(client, owners[index], content))];
        try
        {
            await WaitUntilAsync(
                () => ListNames(factory.TempRootPath).Count == 2,
                "both uploads were admitted");
            await AssertBacklogProblemAsync(await _context.UploadAsync(client, owners[2], SizedPdf(4096)));
            Assert.Equal(2, host.Services.GetRequiredService<ScanBacklogGuard>().Reserved);
        }
        finally
        {
            foreach (GatedContent content in contents)
            {
                content.Release();
            }
        }

        Assert.All(
            await Task.WhenAll(uploads),
            response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        AssertEverythingReleased(host);
    }

    // ------------------------------------------------------------------ failures and release

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CountThatCannotBeRead_RejectsTheUpload_WithoutSideEffects(int failingCheck)
    {
        // The first check runs before the body is read, the second one at the commit.
        using WebApplicationFactory<Program> host = CreateHost(
            limit: 5,
            interceptors: new FailingBacklogQuery(failingCheck));
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(4096));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("UPLOAD_FAILED", await ReadProblemCodeAsync(response));
        await AssertNothingStoredAsync(host);
        await UploadAcceptedAsync(client, ownerId);
    }

    [Theory]
    [InlineData("signature", HttpStatusCode.BadRequest)]
    [InlineData("quota", HttpStatusCode.Conflict)]
    [InlineData("not-committed", HttpStatusCode.InternalServerError)]
    public async Task RejectedUpload_ReleasesItsPlace(string outcome, HttpStatusCode expected)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        using WebApplicationFactory<Program> host = CreateHost(
            limit: 1,
            outcome == "quota" ? new() { [$"StorageQuota:OwnerOverrides:{ownerId}"] = "100" } : null,
            interceptors: outcome == "not-committed"
                ? [new CommitFaultInterceptor(CommitFault.RollBackThenFail)]
                : []);
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(
            client, ownerId, outcome == "signature" ? new byte[64] : SizedPdf(4096));

        Assert.Equal(expected, response.StatusCode);
        await AssertNothingStoredAsync(host);
        await UploadAcceptedAsync(client, await _context.CreateOwnerAsync());
    }

    [Fact]
    public async Task UploadCancelledWhileItWaitsForTheLock_ReleasesEverything()
    {
        using WebApplicationFactory<Program> host = CreateHost(limit: 1);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        await holder.BeginAsync();
        await holder.ExecuteAsync(
            "SELECT pg_advisory_xact_lock(@key)",
            ("key", StorageLockKeys.ScanBacklogKey));
        using var cancellation = new CancellationTokenSource();
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        Task<FileUploadResponse> upload = scope.ServiceProvider
            .GetRequiredService<FileIngestionService>()
            .IngestAsync(
                new MemoryStream(MultipartBody.Create(SizedPdf(4096)).Bytes),
                MultipartBody.ContentType,
                ownerId,
                "cancelled",
                cancellation.Token);
        await WaitForWaitersAsync(StorageLockKeys.ScanBacklogKey, 1);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        await AssertNothingStoredAsync(host);
        Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageQuotaPolicy.GetOwnerLockKey(ownerId)));
        await holder.RollbackAsync();
        await UploadAcceptedAsync(client, ownerId);
    }

    [Fact]
    public async Task UnknownCommitOutcome_ReleasesThePlace_AndTheDatabaseDecides()
    {
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        // The record is committed, but the answer is lost and the check afterwards gets no lock.
        var fault = new CommitFaultInterceptor(CommitFault.LostAcknowledgement, fileId =>
            holder.ExecuteAsync(
                "SELECT pg_advisory_lock(@key)",
                ("key", StorageLockKeys.GetFileKey(fileId))));
        using WebApplicationFactory<Program> host = CreateHost(limit: 2, interceptors: fault);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(4096));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.NotNull(fault.FileId);
        AssertEverythingReleased(host);
        Assert.Equal(1, await CountBacklogAsync());
        await UploadAcceptedAsync(client, ownerId);
        await AssertBacklogProblemAsync(await _context.UploadAsync(client, ownerId, SizedPdf(4096)));
    }

    // ------------------------------------------------------------------ settings and upgrades

    [Fact]
    public async Task LargerExistingBacklog_StartsNormally_AndIsWorkedOff()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        using (WebApplicationFactory<Program> before = CreateHost(limit: 0))
        using (HttpClient client = _context.CreateClient(before))
        {
            // 0 turns the limit off: nothing is checked, and nobody waits for the lock.
            await using DatabaseSession holder = await _context.OpenSessionAsync();
            await holder.ExecuteAsync(
                "SELECT pg_advisory_lock(@key)",
                ("key", StorageLockKeys.ScanBacklogKey));
            for (int index = 0; index < 4; index++)
            {
                await UploadAcceptedAsync(client, ownerId);
            }
        }

        using WebApplicationFactory<Program> host = CreateHost(limit: 2);
        using HttpClient upgraded = _context.CreateClient(host);
        Assert.Equal(HttpStatusCode.OK, (await upgraded.GetAsync("/health/ready")).StatusCode);
        for (int waiting = 4; waiting >= 2; waiting--)
        {
            Assert.Equal(waiting, await CountBacklogAsync());
            await AssertBacklogProblemAsync(await _context.UploadAsync(upgraded, ownerId, SizedPdf(4096)));
            Assert.True(await ScanNextCleanAsync(host));
        }

        await UploadAcceptedAsync(upgraded, ownerId);
    }

    [Fact]
    public async Task RepeatedRejections_WarnOnce()
    {
        var warnings = new ConcurrentQueue<string>();
        await SeedOneOfEachStateAsync();
        using WebApplicationFactory<Program> host = CreateHost(
            limit: 1,
            services: services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((level, message) =>
                {
                    if (level >= LogLevel.Warning && message.StartsWith("Upload was rejected", StringComparison.Ordinal))
                    {
                        warnings.Enqueue(message);
                    }
                })));
        using HttpClient client = _context.CreateClient(host);
        for (int index = 0; index < 3; index++)
        {
            await AssertBacklogProblemAsync(await _context.UploadAsync(
                client, await _context.CreateOwnerAsync(), SizedPdf(4096)));
        }

        Assert.Single(warnings);
    }

    // ------------------------------------------------------------------ cost of the check

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check_UsesTheExistingIndexes_AndStopsAtTheLimit(bool withStatistics)
    {
        const int limit = 200;
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession session = await _context.OpenSessionAsync();
        // Statistics of an empty table are as wrong as they can be.
        await session.ExecuteAsync("""VACUUM ANALYZE "FileRecords";""");
        // Many finished files, failed ones without a planned attempt, and 180 waiting ones.
        await SeedManyAsync(session, ownerId, FileRecordStatus.Clean, 20_000);
        await SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 2_000);
        await SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 150, planned: true);
        await SeedManyAsync(session, ownerId, FileRecordStatus.Scanning, 30);
        await UpdateStatisticsAsync();
        var query = new BacklogPlanRecorder();
        using WebApplicationFactory<Program> host = CreateHost(limit, interceptors: query);
        using HttpClient client = _context.CreateClient(host);

        // Below the limit every waiting file is read, but none of the others.
        await UploadAcceptedAsync(client, ownerId);
        Assert.Equal(2, query.Plans.Count);
        Assert.Equal([180, 181], query.Plans.Select(CountEntriesRead));

        // Above it, reading stops at the limit.
        await SeedManyAsync(session, ownerId, FileRecordStatus.PendingScan, 720);
        await UpdateStatisticsAsync();
        await AssertBacklogProblemAsync(await _context.UploadAsync(client, ownerId, SizedPdf(4096)));
        Assert.Equal(3, query.Plans.Count);
        Assert.Equal(limit, CountEntriesRead(query.Plans.Last()));

        Task UpdateStatisticsAsync() => withStatistics
            ? session.ExecuteAsync("""ANALYZE "FileRecords";""")
            : Task.CompletedTask;
    }

    // ------------------------------------------------------------------ helpers

    private WebApplicationFactory<Program> CreateHost(
        int limit,
        Dictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? services = null,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, target) =>
            {
                target.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ScanBacklog:MaximumWaitingFiles"] = limit.ToString()
                });
                target.AddInMemoryCollection(configuration ?? []);
            });
            builder.ConfigureTestServices(target =>
            {
                services?.Invoke(target);
                target.ConfigureDbContext<FileSentryDbContext>(options =>
                    options.AddInterceptors(interceptors));
            });
        });

    private static void AssertEverythingReleased(WebApplicationFactory<Program> host)
    {
        Assert.Equal(0, host.Services.GetRequiredService<ScanBacklogGuard>().Reserved);
        Assert.Equal(0, host.Services.GetRequiredService<StorageCapacityGuard>().ReservedBytes);
    }

    private static async Task DisposeAsync(HttpClient[] clients, WebApplicationFactory<Program>[] hosts)
    {
        foreach (HttpClient client in clients)
        {
            client.Dispose();
        }

        foreach (WebApplicationFactory<Program> host in hosts)
        {
            await host.DisposeAsync();
        }
    }

    private Task<HttpResponseMessage> StartUploadAsync(HttpClient client, Guid ownerId, HttpContent content) =>
        _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", ownerId, content);

    private async Task<HttpStatusCode> SendStatusAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        Guid ownerId) =>
        (await _context.SendAsync(client, method, path, ownerId)).StatusCode;

    private async Task<Guid> UploadAcceptedAsync(HttpClient client, Guid ownerId)
    {
        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(4096));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("fileId").GetGuid();
    }

    private async Task<Guid[]> CreateOwnersAsync(int count)
    {
        var owners = new Guid[count];
        for (int index = 0; index < count; index++)
        {
            owners[index] = await _context.CreateOwnerAsync();
        }

        return owners;
    }

    // Three of these wait: pending, scanning, and the failed scan with a planned attempt.
    private async Task SeedOneOfEachStateAsync()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        FileRecord planned = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine);
        planned.NextScanAttemptAtUtc = DateTimeOffset.UtcNow.AddHours(1);
        await _context.InsertAsync(
            NewRecord(ownerId, FileRecordStatus.PendingScan, FileStorageState.Quarantine),
            NewRecord(ownerId, FileRecordStatus.Scanning, FileStorageState.Quarantine),
            planned,
            NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine),
            NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean),
            NewRecord(ownerId, FileRecordStatus.Infected, FileStorageState.Deleted),
            NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted));
    }

    private static Task SeedManyAsync(
        DatabaseSession session,
        Guid ownerId,
        FileRecordStatus status,
        int count,
        bool planned = false) =>
        session.ExecuteAsync(
            """
            INSERT INTO "FileRecords" ("Id", "OwnerId", "OriginalFileName", "StorageName", "StorageState",
                "SizeBytes", "Sha256", "DetectedMediaType", "Status", "ScanAttemptCount",
                "NextScanAttemptAtUtc", "CreatedAtUtc")
            SELECT id, @owner, 'seed.pdf', replace(id::text, '-', '') || '.bin', 'Quarantine',
                16, repeat('0', 64), 'application/pdf', @status, 0,
                CASE WHEN @planned THEN now() + interval '1 hour' END, now()
            FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, @count)) AS ids
            """,
            ("owner", ownerId),
            ("status", status.ToString()),
            ("planned", planned),
            ("count", count));

    // Written independently of the query under test.
    private async Task<int> CountBacklogAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .Database
            .SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM "FileRecords"
                WHERE "Status" IN ('PendingScan', 'Scanning')
                   OR ("Status" = 'ScanFailed' AND "NextScanAttemptAtUtc" IS NOT NULL)
                """)
            .SingleAsync();
    }

    private async Task WaitForWaitersAsync(long key, int count, Task? unless = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (unless?.IsCompleted != true
            && await _context.CountAdvisoryLocksAsync(key, granted: false) != count)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task AssertNothingStoredAsync(WebApplicationFactory<Program> host)
    {
        Assert.Equal(0, await CountBacklogAsync());
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        AssertEverythingReleased(host);
    }

    private static async Task<int> AssertAcceptedOrFullAsync(HttpResponseMessage[] responses)
    {
        int accepted = 0;
        foreach (HttpResponseMessage response in responses)
        {
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                accepted++;
            }
            else
            {
                await AssertBacklogProblemAsync(response);
            }
        }

        return accepted;
    }

    private static async Task AssertBacklogProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(BacklogFullCode, problem.RootElement.GetProperty("code").GetString());
        // The same text for every cause, without any number.
        Assert.Equal(
            "Too many files are waiting for a scan. Try again later.",
            problem.RootElement.GetProperty("detail").GetString());
    }

    // Finishes the scan of the oldest pending file. Returns false if none is waiting.
    private static async Task<bool> ScanNextCleanAsync(WebApplicationFactory<Program> host)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var workflow = scope.ServiceProvider.GetRequiredService<FileScanWorkflowService>();
        return await workflow.TryClaimNextAsync(default) is FileScanJob job
            && await workflow.CompleteAndFinalizeAsync(job, ClamAvScanResult.Clean(), default);
    }

    // The number of index entries that the scans of a plan read. Every scan must find its files with
    // the index alone, without filtering out others.
    private static int CountEntriesRead(string plan)
    {
        using JsonDocument document = JsonDocument.Parse(plan);
        int entries = 0;
        int scans = 0;
        Visit(document.RootElement[0].GetProperty("Plan"));
        Assert.Equal(3, scans);
        return entries;

        void Visit(JsonElement node)
        {
            if (node.TryGetProperty("Relation Name", out _))
            {
                scans++;
                Assert.StartsWith("Index", node.GetProperty("Node Type").GetString(), StringComparison.Ordinal);
                Assert.False(node.TryGetProperty("Filter", out _), plan);
                entries += (int)node.GetProperty("Actual Rows").GetDouble();
            }

            if (node.TryGetProperty("Plans", out JsonElement children))
            {
                foreach (JsonElement child in children.EnumerateArray())
                {
                    Visit(child);
                }
            }
        }
    }

    private static bool IsBacklogQuery(DbCommand command) =>
        command.CommandText.Contains("UNION ALL", StringComparison.Ordinal)
        && command.CommandText.Contains("NextScanAttemptAtUtc", StringComparison.Ordinal);

    private sealed class FailingBacklogQuery(int failingCheck) : DbCommandInterceptor
    {
        private int _checks;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            IsBacklogQuery(command) && Interlocked.Increment(ref _checks) == failingCheck
                ? throw new NpgsqlException("Simulated query failure.")
                : ValueTask.FromResult(result);
    }

    // Explains each check directly before it runs, in the same transaction and with the same values.
    private sealed class BacklogPlanRecorder : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Plans { get; } = new();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsBacklogQuery(command))
            {
                await using DbCommand explain = command.Connection!.CreateCommand();
                explain.Transaction = command.Transaction;
                explain.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + command.CommandText;
                explain.Parameters.AddRange(command.Parameters
                    .Cast<NpgsqlParameter>()
                    .Select(parameter => parameter.Clone())
                    .ToArray());
                Plans.Enqueue((string)(await explain.ExecuteScalarAsync(cancellationToken))!);
            }

            return result;
        }
    }

    // One filesystem for all areas, on which only the stored files use space.
    private sealed class LimitedDisk(string storageRoot, long capacity) : IStorageSpaceProbe
    {
        public StorageSpace Read(string directoryPath) => new(
            "shared",
            capacity - new[] { "temp", "quarantine", "clean" }.Sum(area =>
                new DirectoryInfo(Path.Combine(storageRoot, area))
                    .EnumerateFiles()
                    .Sum(file => file.Exists ? file.Length : 0)));
    }
}
