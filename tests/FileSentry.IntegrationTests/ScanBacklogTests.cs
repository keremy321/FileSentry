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

    // Far below the limit uploads share the lock, and close to it they need it alone. Nine files are
    // about to commit under the shared lock and are visible to nobody. The next upload must wait for
    // them: without them it would fit.
    [Fact]
    public async Task UploadCloseToTheLimit_WaitsForEveryUploadThatSharesTheLock()
    {
        const int sharing = 9;
        await using DatabaseSession session = await _context.OpenSessionAsync();
        int limit = await GetMaximumConnectionsAsync(session) + 3;
        Guid[] owners = await CreateOwnersAsync(sharing + 1);
        var pause = new PausedUploadCommits();
        using WebApplicationFactory<Program> first = CreateHost(limit, interceptors: pause);
        using WebApplicationFactory<Program> second = CreateHost(limit);
        using HttpClient firstClient = _context.CreateClient(first);
        using HttpClient secondClient = _context.CreateClient(second);
        Task<HttpResponseMessage>[] shared;
        Task<HttpResponseMessage> last;
        try
        {
            shared = [.. owners.Take(sharing).Select(owner =>
                _context.UploadAsync(firstClient, owner, SizedPdf(4096)))];
            await WaitUntilAsync(() => pause.Waiting == sharing, "the uploads are about to commit");
            Assert.Equal(sharing, await _context.CountAdvisoryLocksAsync(StorageLockKeys.ScanBacklogKey, granted: true));

            await SeedManyAsync(session, owners[0], FileRecordStatus.PendingScan, limit - sharing);
            last = _context.UploadAsync(secondClient, owners[^1], SizedPdf(4096));
            await WaitForWaitersAsync(StorageLockKeys.ScanBacklogKey, 1, unless: last);
            // It gave its shared lock back before it waited for the exclusive one.
            Assert.Equal(sharing, await _context.CountAdvisoryLocksAsync(StorageLockKeys.ScanBacklogKey, granted: true));
        }
        finally
        {
            pause.Release();
        }

        Assert.All(await Task.WhenAll(shared), response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        await AssertBacklogProblemAsync(await last);
        Assert.Equal(limit, await CountBacklogAsync());
        AssertEverythingReleased(first);
        AssertEverythingReleased(second);
    }

    // The backlog is filled and emptied several times, so uploads of two hosts change from the shared
    // to the exclusive lock and back while others are running.
    [Fact]
    public async Task UploadsThatCrossFromTheSharedToTheExclusiveLock_ReachTheLimitExactly()
    {
        const int fills = 4;
        await using DatabaseSession session = await _context.OpenSessionAsync();
        int limit = await GetMaximumConnectionsAsync(session) + 20;
        WebApplicationFactory<Program>[] hosts = [CreateHost(limit), CreateHost(limit)];
        HttpClient[] clients = [.. hosts.Select(host => _context.CreateClient(host))];
        Guid[] owners = await CreateOwnersAsync(8);
        var statuses = new ConcurrentBag<HttpStatusCode>();
        using var done = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        int largestBacklog = 0;
        int filled = 0;

        try
        {
            Task[] uploads = [.. Enumerable.Range(0, 24).Select(async lane =>
            {
                while (!done.IsCancellationRequested)
                {
                    HttpResponseMessage response = await _context.UploadAsync(
                        clients[lane % 2], owners[lane % owners.Length], SizedPdf(1024));
                    statuses.Add(response.StatusCode);
                }
            })];
            while (filled < fills && largestBacklog <= limit && !done.IsCancellationRequested)
            {
                int backlog = await CountBacklogAsync();
                largestBacklog = Math.Max(largestBacklog, backlog);
                if (backlog == limit)
                {
                    filled++;
                    await session.ExecuteAsync(
                        """
                        UPDATE "FileRecords" SET "Status" = 'Infected' WHERE "Id" IN (
                            SELECT "Id" FROM "FileRecords" WHERE "Status" = 'PendingScan' LIMIT @count)
                        """,
                        ("count", limit - 5));
                }
            }

            await done.CancelAsync();
            await Task.WhenAll(uploads).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(limit, largestBacklog);
            Assert.Equal(fills, filled);
            Assert.InRange(await CountBacklogAsync(), 0, limit);
            Assert.Equal(
                [HttpStatusCode.Accepted, HttpStatusCode.ServiceUnavailable],
                statuses.Distinct().Order());
            Assert.All(hosts, AssertEverythingReleased);
        }
        finally
        {
            await done.CancelAsync();
            await DisposeAsync(clients, hosts);
        }
    }

    // All limits together, while files are finished and deleted. A deadlock would end one of the
    // uploads with a 500. Files leave the backlog only while it is exactly full, so the limit is
    // reached again and again, and a backlog above it would stay.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AllLimitsTogether_HoldUnderLoad_WithoutADeadlock(int hostCount)
    {
        const int limit = 6;
        const int finishedFiles = 25;
        const long ownerQuota = 1024 * MiB;
        const long smallQuota = 10 * MiB;
        const long minimumFree = 100 * MiB;
        const long cap = 180 * MiB;
        var probe = new LimitedDisk(factory.StorageRootPath, capacity: 400 * MiB);
        Guid[] owners = await CreateOwnersAsync(6);
        WebApplicationFactory<Program>[] hosts = [.. Enumerable.Range(0, hostCount).Select(_ => CreateHost(
            limit,
            new()
            {
                ["StorageCapacity:MinimumFreeBytes"] = minimumFree.ToString(),
                ["StorageCapacity:MaximumTotalBytes"] = cap.ToString(),
                ["StorageQuota:DefaultOwnerQuotaBytes"] = ownerQuota.ToString(),
                [$"StorageQuota:OwnerOverrides:{owners[0]}"] = smallQuota.ToString()
            },
            services => services.AddSingleton<IStorageSpaceProbe>(probe)))];
        HttpClient[] clients = [.. hosts.Select(host => _context.CreateClient(host))];
        // The owner with the small quota has 2 MiB left.
        FileRecord stored = NewRecord(owners[0], FileRecordStatus.Clean, FileStorageState.Clean);
        stored.SizeBytes = smallQuota - 2 * MiB;
        await _context.InsertAsync(stored);
        byte[] pdf = SizedPdf((int)MiB);
        var statuses = new ConcurrentBag<HttpStatusCode>();
        using var done = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        int largestBacklog = 0;
        int finished = 0;

        try
        {
            Task[] uploads = [.. Enumerable.Range(0, 18).Select(async lane =>
            {
                HttpClient client = clients[lane % clients.Length];
                Guid owner = owners[lane % owners.Length];
                while (!done.IsCancellationRequested)
                {
                    HttpResponseMessage response = await _context.UploadAsync(client, owner, pdf);
                    statuses.Add(response.StatusCode);
                    if (response.StatusCode == HttpStatusCode.Accepted
                        && lane % 2 == 0
                        && await CountBacklogAsync() == limit)
                    {
                        using JsonDocument accepted = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                        Assert.Equal(HttpStatusCode.NoContent, await SendStatusAsync(
                            client,
                            HttpMethod.Delete,
                            $"/api/v1/files/{accepted.RootElement.GetProperty("fileId").GetGuid()}",
                            owner));
                    }
                }
            })];
            while (finished < finishedFiles && largestBacklog <= limit && !done.IsCancellationRequested)
            {
                int backlog = await CountBacklogAsync();
                largestBacklog = Math.Max(largestBacklog, backlog);
                if (backlog == limit && await ScanNextCleanAsync(hosts[0]))
                {
                    finished++;
                }
            }

            await done.CancelAsync();
            await Task.WhenAll(uploads).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(limit, largestBacklog);
            Assert.Equal(finishedFiles, finished);
            Assert.InRange(await CountBacklogAsync(), 0, limit);
            Assert.All(statuses, status => Assert.Contains(status, new[]
            {
                HttpStatusCode.Accepted,
                HttpStatusCode.Conflict,
                HttpStatusCode.InsufficientStorage,
                HttpStatusCode.ServiceUnavailable
            }));
            long totalBytes = 0;
            foreach (Guid owner in owners)
            {
                totalBytes += await _context.GetChargedBytesAsync(owner);
            }

            Assert.InRange(totalBytes, 0, cap);
            Assert.InRange(await _context.GetChargedBytesAsync(owners[0]), 0, smallQuota);
            Assert.True(probe.Read(factory.TempRootPath).AvailableBytes >= minimumFree);
            Assert.Empty(ListNames(factory.TempRootPath));
            Assert.All(hosts, AssertEverythingReleased);
        }
        finally
        {
            await done.CancelAsync();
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

    // The first check runs before the body is read, the second one at the commit. Each uses a function
    // that the other statements before it do not use, and that fails here on the server.
    [Theory]
    [InlineData("set_config(text, text, boolean)")]
    [InlineData("current_setting(text)")]
    public async Task CountThatCannotBeRead_RejectsTheUpload_WithoutSideEffects(string failingFunction)
    {
        await using DatabaseSession session = await _context.OpenSessionAsync();
        await session.ExecuteAsync($"""
            CREATE SCHEMA failing;
            CREATE FUNCTION failing.{failingFunction} RETURNS text LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'Simulated failure.'; END $$;
            """);
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(await _context.GetConnectionStringAsync())
            {
                Pooling = true,
                SearchPath = "failing,pg_catalog,public"
            };
            using WebApplicationFactory<Program> host = CreateHost(
                limit: 5,
                new() { ["ConnectionStrings:PostgreSql"] = connection.ToString() });
            using HttpClient client = _context.CreateClient(host);
            Guid ownerId = await _context.CreateOwnerAsync();

            HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(4096));

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("UPLOAD_FAILED", await ReadProblemCodeAsync(response));
            await AssertNothingStoredAsync(host);
            await session.ExecuteAsync("DROP SCHEMA failing CASCADE");
            await UploadAcceptedAsync(client, ownerId);
        }
        finally
        {
            await session.ExecuteAsync("DROP SCHEMA IF EXISTS failing CASCADE");
        }
    }

    // A process that stops between the check and the commit keeps its connection open.
    [Fact]
    public async Task UploadThatStopsBeforeItsCommit_BlocksOthersOnlyForAShortTime_AndLeavesNothing()
    {
        var pause = new PausedUploadCommits(keepTimeout: true);
        using WebApplicationFactory<Program> stopped = CreateHost(limit: 1, interceptors: pause);
        using WebApplicationFactory<Program> running = CreateHost(limit: 1);
        using HttpClient stoppedClient = _context.CreateClient(stopped);
        using HttpClient runningClient = _context.CreateClient(running);
        Guid[] owners = await CreateOwnersAsync(2);
        try
        {
            Task<HttpResponseMessage> upload = _context.UploadAsync(stoppedClient, owners[0], SizedPdf(4096));
            await WaitUntilAsync(() => pause.Waiting == 1, "the upload is about to commit");

            // It waits for the lock, and gets the place after PostgreSQL ended the other transaction.
            Guid accepted = await UploadAcceptedAsync(runningClient, owners[1]).WaitAsync(TimeSpan.FromSeconds(25));

            pause.Release();
            Assert.Equal(HttpStatusCode.InternalServerError, (await upload).StatusCode);
            Assert.Equal(1, await CountBacklogAsync());
            Assert.Equal(Path.GetFileName(_context.QuarantinePath(accepted)), Assert.Single(ListNames(factory.QuarantineRootPath)));
            Assert.Empty(ListNames(factory.TempRootPath));
            AssertEverythingReleased(stopped);
        }
        finally
        {
            pause.Release();
        }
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
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Check_UsesTheExistingIndexes_AndStopsAtTheLimit(bool withStatistics, bool withReusedPlans)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession session = await _context.OpenSessionAsync();
        int maximumConnections = await GetMaximumConnectionsAsync(session);
        int limit = maximumConnections + 200;
        // Statistics of an empty table are as wrong as they can be.
        await session.ExecuteAsync("""VACUUM ANALYZE "FileRecords";""");
        if (withReusedPlans)
        {
            // A connection can keep the plan of a prepared statement, here from the empty table.
            await session.ExecuteAsync($"""
                SET plan_cache_mode = force_generic_plan;
                PREPARE early AS {LastStatement(ScanBacklogService.CreateEarlyCheck(limit - 1))};
                PREPARE shared AS {LastStatement(ScanBacklogService.CreateSharedCheck(limit))};
                PREPARE exclusive AS {LastStatement(ScanBacklogService.CreateExclusiveCheck(limit))};
                """);
            await AssertEntriesReadAsync(early: 0, shared: 0, exclusive: 0);
        }

        // Many finished files, failed ones without a planned attempt, and 180 waiting ones.
        await SeedManyAsync(session, ownerId, FileRecordStatus.Clean, 20_000);
        await SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 2_000);
        await SeedManyAsync(session, ownerId, FileRecordStatus.ScanFailed, 150, planned: true);
        await SeedManyAsync(session, ownerId, FileRecordStatus.Scanning, 30);

        // Below the limit every waiting file is read, but none of the others.
        await AssertEntriesReadAsync(early: 180, shared: 180, exclusive: 180);

        // Above it, each count stops one entry after the number that it allows.
        await SeedManyAsync(session, ownerId, FileRecordStatus.PendingScan, 720);
        await AssertEntriesReadAsync(early: limit, shared: 201, exclusive: limit + 1);
        if (withReusedPlans)
        {
            await session.ExecuteAsync("DEALLOCATE early; DEALLOCATE shared; DEALLOCATE exclusive;");
        }

        // Every batch runs as in an upload, only with EXPLAIN in front of its last statement. So the
        // count is planned after the settings of the same batch were changed.
        async Task AssertEntriesReadAsync(int early, int shared, int exclusive)
        {
            if (withStatistics)
            {
                await session.ExecuteAsync("""ANALYZE "FileRecords";""");
            }

            Assert.Equal(early, await ExplainAsync("early", ScanBacklogService.CreateEarlyCheck(limit - 1)));
            await session.BeginAsync();
            Assert.Equal(shared, await ExplainAsync("shared", ScanBacklogService.CreateSharedCheck(limit)));
            Assert.Equal(1, await _context.CountAdvisoryLocksAsync(StorageLockKeys.ScanBacklogKey, granted: true));
            Assert.Equal(exclusive, await ExplainAsync("exclusive", ScanBacklogService.CreateExclusiveCheck(limit)));
            await session.RollbackAsync();
        }

        async Task<int> ExplainAsync(string name, NpgsqlBatch batch)
        {
            await using (batch)
            {
                NpgsqlBatchCommand count = batch.BatchCommands[^1];
                if (withReusedPlans)
                {
                    count.CommandText = $"EXECUTE {name}({count.Parameters[0].Value})";
                    count.Parameters.Clear();
                }

                count.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + count.CommandText;
                return CountEntriesRead(await session.LastValueAsync(batch));
            }
        }

        static string LastStatement(NpgsqlBatch batch) => batch.BatchCommands[^1].CommandText;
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

    internal static Task SeedManyAsync(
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
    internal static int CountEntriesRead(string plan)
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

    private static async Task<int> GetMaximumConnectionsAsync(DatabaseSession session) =>
        await session.ScalarAsync<int>("SELECT current_setting('max_connections')::int");

    // Holds every upload directly before its COMMIT, with all its locks.
    private sealed class PausedUploadCommits(bool keepTimeout = false) : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiting;

        public int Waiting => Volatile.Read(ref _waiting);

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (CommitFaultInterceptor.FindUploadFileId(eventData.Context) is not null)
            {
                // PostgreSQL would end a paused transaction after 10 seconds, too early on a slow machine.
                if (!keepTimeout)
                {
                    await using DbCommand command = transaction.Connection!.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "SET LOCAL idle_in_transaction_session_timeout = 0";
                    await command.ExecuteNonQueryAsync(CancellationToken.None);
                }

                Interlocked.Increment(ref _waiting);
                await _released.Task.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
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
                    .Where(file => file.Name != StorageMarker.FileName)
                    .Sum(file => file.Exists ? file.Length : 0)));
    }
}
