using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The free-space reserve and the optional total cap, against real PostgreSQL and real files.
// Free space comes from a simulated disk that subtracts the bytes really present in the storage
// areas, so tests can place the limit exactly and choose which areas share a filesystem.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageCapacityTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;
    private const long MinimumFree = 64 * MiB;
    private const long UploadReservation = StorageCapacityGuard.UploadReservationBytes;
    private const string CapacityExceededCode = "STORAGE_CAPACITY_EXCEEDED";

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ------------------------------------------------------------------ free-space reserve

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PausedUploads_CannotTogetherUseTheReservedSpace(bool sharedFilesystem)
    {
        // Room for exactly two uploads. On one shared filesystem each needs both copies there;
        // on separate ones each filesystem holds one copy. Clean storage shares only the first
        // one, where uploads also leave 10 MiB for a promotion.
        SimulatedDisk disk = sharedFilesystem
            ? SimulatedDisk.Shared(MinimumFree + 51 * MiB)
            : SimulatedDisk.Separate(MinimumFree + 21 * MiB, MinimumFree + 21 * MiB, MinimumFree);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        StorageCapacityGuard guard = Guard(host);
        Guid[] owners = [await _context.CreateOwnerAsync(), await _context.CreateOwnerAsync()];
        Guid rejectedOwner = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(256 * 1024);
        MultipartBody body = MultipartBody.Create(pdf);
        GatedContent[] contents = [.. owners.Select(_ => body.ToGatedContent(body.FileStart + (160 * 1024)))];
        Task<HttpResponseMessage>[] uploads =
            [.. owners.Select((owner, index) => StartUploadAsync(client, owner, contents[index]))];

        try
        {
            // Both are now part-way through writing their temp files.
            await WaitUntilAsync(
                () => TempLengths().Count(length => length > 0) == 2,
                "both uploads are writing temp files");
            Assert.Equal(2 * UploadReservation, guard.ReservedBytes);

            // The free space still looks sufficient for a third upload on its own.
            Assert.True(disk.Read(factory.TempRootPath).AvailableBytes
                >= MinimumFree + (sharedFilesystem ? 20 : 10) * MiB);
            // The rest of this body is never sent, so a response proves it was not awaited.
            GatedContent unread = body.ToGatedContent(body.FileStart + 1);
            try
            {
                HttpResponseMessage rejected = await StartUploadAsync(client, rejectedOwner, unread)
                    .WaitAsync(TimeSpan.FromSeconds(20));
                await AssertCapacityProblemAsync(rejected);
            }
            finally
            {
                unread.Release();
            }

            Assert.Equal(2, ListNames(factory.TempRootPath).Count);
            Assert.Empty(ListNames(factory.QuarantineRootPath));
            Assert.Equal(2 * UploadReservation, guard.ReservedBytes);
        }
        finally
        {
            foreach (GatedContent content in contents)
            {
                content.Release();
            }
        }

        foreach (HttpResponseMessage response in await Task.WhenAll(uploads))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.Equal(0, guard.ReservedBytes);
        await AssertNothingStoredAsync(rejectedOwner);
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, rejectedOwner, pdf)).StatusCode);
    }

    [Fact]
    public async Task ConcurrentUploads_NeverPushFreeSpaceBelowTheMinimum()
    {
        SimulatedDisk disk = SimulatedDisk.Shared(MinimumFree + 70 * MiB);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        byte[] pdf = SizedPdf((int)(6 * MiB));
        Guid[] owners = await CreateOwnersAsync(12);

        HttpResponseMessage[] responses = await Task.WhenAll(
            owners.Select(owner => _context.UploadAsync(client, owner, pdf)));

        // One upload needs at most 30 MiB and leaves at most 12 MiB more in use while it runs, so
        // the first two always fit. After seven accepted files the space is gone.
        Assert.InRange(await AssertAcceptedOrRejectedAsync(responses), 2, 7);
        Assert.True(disk.Read(factory.TempRootPath).AvailableBytes >= MinimumFree);
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Equal(
            responses.Count(response => response.StatusCode == HttpStatusCode.Accepted),
            ListNames(factory.QuarantineRootPath).Count);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    [InlineData("clean")]
    public async Task UnreadableFreeSpace_RejectsTheUpload_WithoutSideEffects(string unreadableArea)
    {
        SimulatedDisk disk = SimulatedDisk.Shared(long.MaxValue);
        disk.UnreadableArea = unreadableArea;
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();

        await AssertCapacityProblemAsync(
            await _context.UploadAsync(client, ownerId, SizedPdf(1024)));

        await AssertNothingStoredAsync(ownerId);
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, Guard(host).ReservedBytes);
        _context.AssertLogsContainNo();
    }

    // ------------------------------------------------------------------ release on every exit

    [Theory]
    [InlineData("accepted", HttpStatusCode.Accepted)]
    [InlineData("signature", HttpStatusCode.BadRequest)]
    [InlineData("empty", HttpStatusCode.BadRequest)]
    [InlineData("multipart", HttpStatusCode.BadRequest)]
    [InlineData("too-large", HttpStatusCode.RequestEntityTooLarge)]
    [InlineData("quota", HttpStatusCode.Conflict)]
    [InlineData("temp-io-error", HttpStatusCode.InternalServerError)]
    [InlineData("not-committed", HttpStatusCode.InternalServerError)]
    [InlineData("disk-full", HttpStatusCode.InsufficientStorage)]
    public async Task Reservation_IsReleased_WhenTheUploadEnds(string outcome, HttpStatusCode expected)
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid tempIdentifier = Guid.NewGuid();
        string collidingPath = Path.Combine(
            factory.TempRootPath,
            $"{tempIdentifier:N}{StoragePathProvider.TempNameSuffix}");
        IInterceptor[] interceptors = outcome switch
        {
            "not-committed" => [new CommitFaultInterceptor(CommitFault.RollBackThenFail)],
            "disk-full" => [new DiskFullInterceptor()],
            _ => []
        };
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            configuration: outcome == "quota"
                ? new() { [$"StorageQuota:OwnerOverrides:{ownerId}"] = "100" }
                : null,
            services: services =>
            {
                if (outcome == "temp-io-error")
                {
                    services.AddSingleton<TempIdentifierSource>(() => tempIdentifier);
                }
            },
            interceptors: interceptors);
        using HttpClient client = _context.CreateClient(host);
        if (outcome == "temp-io-error")
        {
            WriteFile(collidingPath, 1);
        }

        byte[] file = outcome switch
        {
            "signature" => new byte[64],
            "empty" => [],
            "too-large" => SizedPdf((int)FileIngestionService.MaximumFileSizeBytes + 1),
            _ => SizedPdf(4096)
        };
        MultipartBody body = MultipartBody.Create(file);
        using var content = new ByteArrayContent(
            outcome == "multipart" ? body.Bytes[..(body.FileStart + 100)] : body.Bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MultipartBody.ContentType);

        HttpResponseMessage response = await _context.SendAsync(
            client, HttpMethod.Post, "/api/v1/files", ownerId, content);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(outcome == "temp-io-error" ? 1 : 0, ListNames(factory.TempRootPath).Count);
        Assert.Equal(outcome == "accepted" ? 1 : 0, ListNames(factory.QuarantineRootPath).Count);
    }

    [Fact]
    public async Task Reservation_IsReleased_WhenTheUploadIsCancelledWhileStreaming()
    {
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        Guid ownerId = await _context.CreateOwnerAsync();
        MultipartBody body = MultipartBody.Create(SizedPdf(256 * 1024));
        await using var stalled = new StallingStream(body.Bytes, body.FileStart + (160 * 1024));
        using var cancellation = new CancellationTokenSource();
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        Task<FileUploadResponse> upload = scope.ServiceProvider
            .GetRequiredService<FileIngestionService>()
            .IngestAsync(stalled, MultipartBody.ContentType, ownerId, "cancelled", cancellation.Token);
        await stalled.Stalled.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(UploadReservation, Guard(host).ReservedBytes);
        Assert.Single(ListNames(factory.TempRootPath));

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Empty(ListNames(factory.TempRootPath));
        await AssertNothingStoredAsync(ownerId);
    }

    [Fact]
    public async Task UnknownCommitOutcome_ReleasesTheReservation_AndCountsTheKeptBytes()
    {
        const int size = 4096;
        Guid ownerId = await _context.CreateOwnerAsync();
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        Task? held = null;
        var fault = new CommitFaultInterceptor(CommitFault.FailBeforeCommit, async fileId =>
        {
            long fileKey = StorageLockKeys.GetFileKey(fileId);
            held = holder.ExecuteInBackground("SELECT pg_advisory_lock(@key)", ("key", fileKey));
            await _context.WaitForAdvisoryLockAsync(fileKey, granted: false);
        });
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            interceptors: fault);
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(size));
        await held!.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(File.Exists(_context.QuarantinePath(fault.FileId!.Value)));
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(size, Guard(host).Uncharged.CurrentBytes);
    }

    [Fact]
    public async Task Reservation_IsHeldUntilCleanupEnds_AndATempFileThatStaysIsCounted()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        StorageCapacityGuard? guard = null;
        long? reservedDuringCleanup = null;
        long? countedDuringCleanup = null;
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            services: services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((_, message) =>
                {
                    // Logged by the cleanup itself, after it failed to delete the file.
                    if (message.StartsWith("A temporary upload file could not be removed", StringComparison.Ordinal))
                    {
                        reservedDuringCleanup = guard!.ReservedBytes;
                        countedDuringCleanup = guard.Uncharged.CurrentBytes;
                    }
                })));
        guard = Guard(host);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        const int size = 4096;
        // Not a valid file. The trailing field holds the request open after the temp file was
        // written, so the directory can be made read-only before the cleanup.
        MultipartBody body = MultipartBody.Create(new byte[size], withTrailingField: true);
        GatedContent content = body.ToGatedContent(body.TrailingFieldValueStart + 4);
        Task<HttpResponseMessage> upload = StartUploadAsync(client, ownerId, content);
        try
        {
            await WaitUntilAsync(() => TempLengths().Contains(size), "the temp file is complete");
            SetDirectoryMode(factory.TempRootPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            content.Release();

            Assert.Equal(HttpStatusCode.BadRequest, (await upload).StatusCode);
        }
        finally
        {
            content.Release();
            RestoreDirectoryMode(factory.TempRootPath);
        }

        Assert.Single(ListNames(factory.TempRootPath));
        Assert.Equal(2 * size, reservedDuringCleanup);
        // Its size is not known to the cleanup, so the largest possible one is counted, and
        // before the reservation ends.
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, countedDuringCleanup);
        Assert.Equal(FileIngestionService.MaximumFileSizeBytes, guard.Uncharged.CurrentBytes);
        Assert.Equal(0, guard.ReservedBytes);
    }

    [Fact]
    public async Task UncommittedQuarantineBytesThatCannotBeRemoved_AreCounted()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        const int size = 4096;
        var fault = new CommitFaultInterceptor(CommitFault.RollBackThenFail, _ =>
        {
            SetDirectoryMode(
                factory.QuarantineRootPath,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return Task.CompletedTask;
        });
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            interceptors: fault);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        try
        {
            Assert.Equal(
                HttpStatusCode.InternalServerError,
                (await _context.UploadAsync(client, ownerId, SizedPdf(size))).StatusCode);
        }
        finally
        {
            RestoreDirectoryMode(factory.QuarantineRootPath);
        }

        Assert.True(File.Exists(_context.QuarantinePath(fault.FileId!.Value)));
        await AssertNothingStoredAsync(ownerId);
        Assert.Equal(size, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // ------------------------------------------------------------------ total cap

    [Fact]
    public async Task TotalCap_UploadFinishingDuringTheCheck_IsNeverMissed()
    {
        // The first upload is reserved when the second one is checked, and stored when that
        // check ends. The check runs its query, waits here, and then decides: had it read the
        // reservations after the query, it would have seen the first upload in neither.
        bool secondUploadStarted = false;
        var totalQuery = new CommandPauseInterceptor(
            command => Volatile.Read(ref secondUploadStarted)
                && command.CommandText.Contains("sum(", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("OwnerId", StringComparison.Ordinal),
            afterExecution: true);
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            maximumTotalBytes: 2 * UploadReservation - 1,
            interceptors: totalQuery);
        using HttpClient client = _context.CreateClient(host);
        Guid[] owners = await CreateOwnersAsync(2);
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent content = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> first = StartUploadAsync(client, owners[0], content);
        Task<HttpResponseMessage> second;
        try
        {
            await WaitUntilAsync(
                () => ListNames(factory.TempRootPath).Count == 1,
                "the first upload was admitted");
            Volatile.Write(ref secondUploadStarted, true);
            second = _context.UploadAsync(client, owners[1], SizedPdf(4096));
            await totalQuery.Gate.WaitUntilReachedAsync();

            content.Release();
            Assert.Equal(HttpStatusCode.Accepted, (await first).StatusCode);
        }
        finally
        {
            content.Release();
            totalQuery.Gate.Release();
        }

        await AssertCapacityProblemAsync(await second);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task TotalCap_CountsLeftoversThatAppearedWhileTheBodyWasRead()
    {
        const long cap = 30 * MiB;
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue), cap);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent content = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> upload = StartUploadAsync(client, ownerId, content);
        try
        {
            await WaitUntilAsync(
                () => ListNames(factory.TempRootPath).Count == 1,
                "the upload was admitted");
            Guard(host).Uncharged.Add(cap - 4095);
        }
        finally
        {
            content.Release();
        }

        await AssertCapacityProblemAsync(await upload);
        await AssertNothingStoredAsync(ownerId);
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task TotalCap_HoldsAcrossOwnersAndProcesses_ThroughTheDatabaseLock()
    {
        // Three hosts share the database but not their in-process reservations, so only the
        // database lock can keep their owners from filling the last 20 MiB three times over.
        const long cap = 40 * MiB;
        const int uploadSize = (int)(8 * MiB);
        await SeedChargedBytesAsync(20 * MiB);
        Guid[] owners = await CreateOwnersAsync(3);
        WebApplicationFactory<Program>[] hosts =
            [.. owners.Select(_ => CreateHost(SimulatedDisk.Shared(long.MaxValue), cap))];
        HttpClient[] clients = [.. hosts.Select(host => _context.CreateClient(host))];
        MultipartBody body = MultipartBody.Create(SizedPdf(uploadSize));
        GatedContent[] contents = [.. owners.Select(_ => body.ToGatedContent(body.FileStart + 1))];
        await using DatabaseSession holder = await _context.OpenSessionAsync();

        try
        {
            Task<HttpResponseMessage>[] uploads = [.. owners.Select((owner, index) =>
                StartUploadAsync(clients[index], owner, contents[index]))];
            await WaitUntilAsync(
                () => ListNames(factory.TempRootPath).Count == 3,
                "every upload was admitted");
            // No upload holds the deployment-wide lock while its body is being read.
            Assert.Equal(0, await _context.CountAdvisoryLocksAsync(StorageLockKeys.TotalCapacityKey));

            await holder.BeginAsync();
            await holder.ExecuteAsync(
                "SELECT pg_advisory_xact_lock(@key)",
                ("key", StorageLockKeys.TotalCapacityKey));
            foreach (GatedContent content in contents)
            {
                content.Release();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (await _context.CountAdvisoryLocksAsync(StorageLockKeys.TotalCapacityKey, granted: false) < 3)
            {
                await Task.Delay(20, timeout.Token);
            }

            // The documented order: the owner lock is already held, no file has reached
            // quarantine yet.
            foreach (Guid owner in owners)
            {
                Assert.Equal(1, await _context.CountAdvisoryLocksAsync(
                    StorageQuotaPolicy.GetOwnerLockKey(owner),
                    granted: true));
            }

            Assert.Empty(ListNames(factory.QuarantineRootPath));
            await holder.CommitAsync();

            HttpResponseMessage[] responses = await Task.WhenAll(uploads)
                .WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(2, await AssertAcceptedOrRejectedAsync(responses));
            Assert.Equal(20 * MiB + 2 * uploadSize, await GetTotalChargedBytesAsync());
            Assert.Equal(2, ListNames(factory.QuarantineRootPath).Count);
            Assert.Empty(ListNames(factory.TempRootPath));
            int rejected = Array.FindIndex(responses, response =>
                response.StatusCode != HttpStatusCode.Accepted);
            await AssertNothingStoredAsync(owners[rejected]);
            Assert.All(hosts, host => Assert.Equal(0, Guard(host).ReservedBytes));
        }
        finally
        {
            foreach (GatedContent content in contents)
            {
                content.Release();
            }

            await holder.RollbackAsync();
            foreach (HttpClient client in clients)
            {
                client.Dispose();
            }

            foreach (WebApplicationFactory<Program> host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task TotalCap_CountsUploadsStillInProgress()
    {
        // 40 MiB of cap admits two uploads of any size while neither has committed a byte.
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            maximumTotalBytes: 40 * MiB);
        using HttpClient client = _context.CreateClient(host);
        Guid[] owners = await CreateOwnersAsync(3);
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent[] contents = [.. owners.Take(2).Select(_ => body.ToGatedContent(body.FileStart + 1))];
        Task<HttpResponseMessage>[] uploads = new Task<HttpResponseMessage>[2];
        try
        {
            for (int index = 0; index < uploads.Length; index++)
            {
                uploads[index] = StartUploadAsync(client, owners[index], contents[index]);
                int expected = index + 1;
                await WaitUntilAsync(
                    () => ListNames(factory.TempRootPath).Count == expected,
                    "the upload was admitted");
            }

            await AssertCapacityProblemAsync(
                await _context.UploadAsync(client, owners[2], SizedPdf(4096)));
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
        await AssertNothingStoredAsync(owners[2]);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task TotalCap_ManyOwnersRacing_NeverExceedIt()
    {
        const long cap = 60 * MiB;
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            cap);
        using HttpClient client = _context.CreateClient(host);
        byte[] pdf = SizedPdf((int)(9 * MiB));

        for (int round = 0; round < 3; round++)
        {
            Guid[] owners = await CreateOwnersAsync(8);
            await AssertAcceptedOrRejectedAsync(await Task.WhenAll(
                owners.Select(owner => _context.UploadAsync(client, owner, pdf))));
            Assert.InRange(await GetTotalChargedBytesAsync(), 0, cap);
        }

        Assert.Equal(
            await GetTotalChargedBytesAsync(),
            StoredFiles(factory.QuarantineRootPath).Sum(path => new FileInfo(path).Length));
        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("orphan")]
    [InlineData("deleted")]
    [InlineData("duplicate")]
    [InlineData("promoting")]
    public async Task TotalCap_CountsUnchargedLeftovers(string kind)
    {
        const long cap = 30 * MiB;
        const long leftover = 11 * MiB;
        Guid ownerId = await _context.CreateOwnerAsync();
        long charged = 0;
        string path;
        if (kind == "temp")
        {
            path = _context.NewTempPath();
        }
        else if (kind == "orphan")
        {
            path = _context.QuarantinePath(Guid.NewGuid());
        }
        else
        {
            bool deleted = kind == "deleted";
            FileRecord record = NewRecord(
                ownerId,
                deleted ? FileRecordStatus.Deleted : FileRecordStatus.PendingScan,
                deleted ? FileStorageState.Deleted : FileStorageState.Quarantine,
                sizeBytes: 16);
            await _context.InsertAsync(record);
            charged = deleted ? 0 : 16;
            path = kind == "promoting"
                ? _context.PromotionPath(record.Id)
                : _context.CleanPath(record.Id);
        }

        WriteFile(path, leftover);
        SimulatedDisk disk = SimulatedDisk.Shared(long.MaxValue);
        using (WebApplicationFactory<Program> host = CreateHost(disk, cap))
        using (HttpClient client = _context.CreateClient(host))
        {
            await AssertCapacityProblemAsync(
                await _context.UploadAsync(client, ownerId, SizedPdf(1024)));
            Assert.Equal(leftover, Guard(host).Uncharged.CurrentBytes);
        }

        File.Delete(path);
        using WebApplicationFactory<Program> restarted = CreateHost(disk, cap);
        using HttpClient restartedClient = _context.CreateClient(restarted);
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(restartedClient, ownerId, SizedPdf(1024))).StatusCode);
        Assert.Equal(charged + 1024, await _context.GetChargedBytesAsync(ownerId));
    }

    [Fact]
    public async Task TotalCap_UnreadableStorageArea_RejectsTheUpload()
    {
        if (!CanEnforcePosixPermissions())
        {
            return;
        }

        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue),
            maximumTotalBytes: 100 * MiB);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        // The area cannot be listed, but its marker can still be opened.
        SetDirectoryMode(factory.CleanRootPath, UnixFileMode.UserExecute);
        try
        {
            await AssertCapacityProblemAsync(
                await _context.UploadAsync(client, ownerId, SizedPdf(1024)));
        }
        finally
        {
            RestoreDirectoryMode(factory.CleanRootPath);
        }

        await AssertNothingStoredAsync(ownerId);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, ownerId, SizedPdf(1024))).StatusCode);
    }

    [Fact]
    public async Task TotalCap_CanceledUpload_LeavesTheListingRunning_ForTheNextUpload()
    {
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 1024);
        int listings = 0;
        CommandPauseInterceptor listing = PauseListing(() => listings++);
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue), 100 * MiB, interceptors: listing);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        try
        {
            using var cancellation = new CancellationTokenSource();
            Task canceled = ReserveAsync(host, cancellation.Token);
            await listing.Gate.WaitUntilReachedAsync();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.Equal(0, Guard(host).ReservedBytes);

            // Two more uploads wait for the same listing.
            Task<HttpResponseMessage>[] uploads =
                [.. Enumerable.Range(0, 2).Select(_ => _context.UploadAsync(client, ownerId, SizedPdf(1024)))];
            await WaitUntilAsync(
                () => Guard(host).ReservedBytes == 2 * UploadReservation,
                "both uploads wait");
            listing.Gate.Release();

            Assert.All(
                await Task.WhenAll(uploads),
                response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        }
        finally
        {
            listing.Gate.Release();
        }

        Assert.Equal(1, listings);
        Assert.Equal(1024, Guard(host).Uncharged.CurrentBytes);
    }

    [Fact]
    public async Task TotalCap_HoldsForUploadsThatWaitedForTheListing()
    {
        // The leftovers and what is added during the listing leave room for two of the uploads.
        const long cap = 80 * MiB;
        const long leftover = 11 * MiB;
        const int uploadSize = (int)(9 * MiB);
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), leftover);
        CommandPauseInterceptor listing = PauseListing();
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue), cap, interceptors: listing);
        using HttpClient client = _context.CreateClient(host);
        Guid[] owners = await CreateOwnersAsync(4);
        try
        {
            Task<HttpResponseMessage>[] uploads =
                [.. owners.Select(owner => _context.UploadAsync(client, owner, SizedPdf(uploadSize)))];
            await listing.Gate.WaitUntilReachedAsync();
            await WaitUntilAsync(
                () => Guard(host).ReservedBytes == owners.Length * UploadReservation,
                "all uploads wait");
            Guard(host).Uncharged.Add(leftover);
            // A file that another process commits during the listing.
            await SeedChargedBytesAsync(30 * MiB);
            listing.Gate.Release();

            await AssertAcceptedOrRejectedAsync(await Task.WhenAll(uploads));
            // One after the other, until the limit is reached.
            HttpResponseMessage response;
            do
            {
                response = await _context.UploadAsync(client, owners[0], SizedPdf(uploadSize));
            }
            while (response.StatusCode == HttpStatusCode.Accepted);
            await AssertCapacityProblemAsync(response);
        }
        finally
        {
            listing.Gate.Release();
        }

        long charged = await GetTotalChargedBytesAsync();
        Assert.Equal(2 * leftover, Guard(host).Uncharged.CurrentBytes);
        Assert.InRange(charged + 2 * leftover, cap - UploadReservation, cap);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task TotalCap_StorageReplacedDuringTheListing_RejectsTheUpload_AndForgetsTheResult()
    {
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 1024);
        CommandPauseInterceptor listing = PauseListing();
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue), 100 * MiB, interceptors: listing);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        string marker = Path.Combine(factory.CleanRootPath, StorageMarker.FileName);
        string hidden = Path.Combine(factory.StorageRootPath, "hidden-marker");
        try
        {
            Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, SizedPdf(1024));
            await listing.Gate.WaitUntilReachedAsync();
            File.Move(marker, hidden);
            listing.Gate.Release();
            await AssertCapacityProblemAsync(await upload);
        }
        finally
        {
            listing.Gate.Release();
            if (File.Exists(hidden))
            {
                File.Move(hidden, marker);
            }
        }

        // The wrong result was not kept.
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, ownerId, SizedPdf(1024))).StatusCode);
        Assert.Equal(1024, Guard(host).Uncharged.CurrentBytes);
    }

    // The volume is back before the listing ends, so a check at the end alone would keep a result without the leftover.
    [Theory]
    [InlineData("temp", 1)]
    [InlineData("quarantine", 1)]
    [InlineData("quarantine, replaced by another volume", 501)]
    [InlineData("quarantine, before its listing", 0)]
    public async Task TotalCap_StorageLostAndBackDuringTheListing_RejectsTheUpload_AndForgetsTheResult(
        string lost, int otherFiles)
    {
        const long leftoverBytes = 5000;
        bool isTemp = lost == "temp";
        bool isLostBeforeListing = lost.EndsWith("before its listing", StringComparison.Ordinal);
        bool isReplaced = lost.EndsWith("replaced by another volume", StringComparison.Ordinal);
        string root = isTemp ? factory.TempRootPath : factory.QuarantineRootPath;
        string leftover = isTemp ? _context.NewTempPath() : _context.QuarantinePath(Guid.NewGuid());
        string marker = Path.Combine(root, StorageMarker.FileName);
        string hiddenLeftover = Path.Combine(factory.StorageRootPath, "hidden-leftover");
        string hiddenMarker = Path.Combine(factory.StorageRootPath, "hidden-marker");
        WriteFile(leftover, leftoverBytes);
        for (int index = 0; index < otherFiles; index++)
        {
            WriteFile(_context.QuarantinePath(Guid.NewGuid()), 1);
        }

        // Its lookup is the last one of the listing.
        WriteFile(_context.CleanPath(Guid.NewGuid()), 1);

        bool isLost = false;
        void Lose()
        {
            File.Move(leftover, hiddenLeftover);
            File.Move(marker, hiddenMarker);
            if (isReplaced)
            {
                // The file is not missing then, but it has another length.
                WriteFile(leftover, 0);
            }

            isLost = true;
        }

        void Return()
        {
            File.Move(hiddenLeftover, leftover, overwrite: true);
            File.Move(hiddenMarker, marker);
            isLost = false;
        }

        // The volume is lost at the first lookup, if not before, and is back at the next one.
        bool wasLost = false;
        CommandPauseInterceptor listing = PauseListing(() =>
        {
            if (isLost)
            {
                Return();
            }
            else if (!wasLost)
            {
                Lose();
            }

            wasLost = true;
        });
        listing.Gate.Release();
        using WebApplicationFactory<Program> host = WithControlledGate(
            CreateHost(SimulatedDisk.Shared(long.MaxValue), 100 * MiB, interceptors: listing),
            out Func<ControlledStorageGate> gate);
        // The start needs all three areas.
        _ = host.Services;
        if (isTemp)
        {
            Lose();
        }
        else if (isLostBeforeListing)
        {
            // The check after temp storage is the first one.
            gate().AfterCheck = () =>
            {
                gate().AfterCheck = null;
                Lose();
            };
        }

        try
        {
            FileIngestionException rejected = await Assert.ThrowsAsync<FileIngestionException>(
                () => ReserveAsync(host, default));
            Assert.Equal(CapacityExceededCode, rejected.Code);
            Assert.True(isLost);
            Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
        }
        finally
        {
            if (isLost)
            {
                Return();
            }
        }

        wasLost = true;
        await ReserveAsync(host, default);
        Assert.Equal(leftoverBytes + otherFiles + 1, Guard(host).Uncharged.CurrentBytes);
    }

    // A loss can be shorter than a batch, so a missing file counts as nothing only after a check of its own.
    [Fact]
    public async Task TotalCap_AFileThatDisappearsDuringTheListing_CountsAsNothing_OnlyAfterAnotherCheck()
    {
        async Task<int> CountChecksAsync(bool disappears)
        {
            string leftover = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 5000);
            CommandPauseInterceptor listing = PauseListing(() =>
            {
                if (disappears)
                {
                    File.Delete(leftover);
                }
            });
            listing.Gate.Release();
            using WebApplicationFactory<Program> host = WithControlledGate(
                CreateHost(SimulatedDisk.Shared(long.MaxValue), 100 * MiB, interceptors: listing),
                out Func<ControlledStorageGate> gate);
            _ = host.Services;
            gate().Checks = 0;
            await ReserveAsync(host, default);
            Assert.Equal(disappears ? 0 : 5000, Guard(host).Uncharged.CurrentBytes);
            File.Delete(leftover);
            return gate().Checks;
        }

        Assert.Equal(await CountChecksAsync(disappears: false) + 1, await CountChecksAsync(disappears: true));
    }

    [Fact]
    public async Task TotalCap_StoppingTheApi_EndsTheListing_BeforeItsServicesAreGone()
    {
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 1024);
        CommandPauseInterceptor listing = PauseListing();
        using WebApplicationFactory<Program> host = CreateHost(
            SimulatedDisk.Shared(long.MaxValue), 100 * MiB, interceptors: listing);
        var measurement = host.Services.GetRequiredService<UnchargedStorageMeasurement>();
        // The host stops these in the opposite order and waits for each. So the listing ends before the lock is released.
        List<IHostedService> hosted = [.. host.Services.GetServices<IHostedService>()];
        Assert.InRange(hosted.IndexOf(measurement), hosted.FindIndex(service => service is StorageUseLock) + 1, hosted.Count);
        // The host disposes its services when it has stopped.
        StorageCapacityGuard guard = Guard(host);
        try
        {
            Task upload = ReserveAsync(host, default);
            await listing.Gate.WaitUntilReachedAsync();
            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

            Task stop = measurement.StopAsync(default);
            Assert.False(stop.IsCompleted);
            listing.Gate.Release();
            await stop.WaitAsync(TimeSpan.FromSeconds(20));

            FileIngestionException rejected = await Assert.ThrowsAsync<FileIngestionException>(() => upload);
            Assert.Equal(CapacityExceededCode, rejected.Code);
            Assert.Equal(0, guard.Uncharged.CurrentBytes);
            Assert.Equal(0, guard.ReservedBytes);
        }
        finally
        {
            listing.Gate.Release();
        }
    }

    // ------------------------------------------------------------------ other operations

    [Fact]
    public async Task DownloadsDeletesAndMaintenance_WorkWhileTheLimitIsReached()
    {
        SimulatedDisk disk = SimulatedDisk.Shared(long.MaxValue);
        using WebApplicationFactory<Program> host = CreateHost(disk, maximumTotalBytes: 20 * MiB);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(4096);
        Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);
        Assert.True(await ScanCleanAsync(host, new ManualTime()));
        string orphanPath = WriteFile(_context.QuarantinePath(Guid.NewGuid()), 64, Old);

        disk.Capacity = 0;
        await AssertCapacityProblemAsync(await _context.UploadAsync(client, ownerId, pdf));

        HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{fileId}/download", ownerId);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());
        StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(orphanPath));
        HttpResponseMessage delete = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{fileId}", ownerId);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        await AssertNothingStoredAsync(ownerId);
        Assert.Empty(ListNames(factory.CleanRootPath));
    }

    // ------------------------------------------------------------------ promotion

    [Theory]
    [InlineData("low-shared")]
    [InlineData("low-separate")]
    [InlineData("unreadable")]
    public async Task PromotionWithoutSpace_IsDeferred_NeverTerminal_AndResumesWhenSpaceReturns(string shortage)
    {
        const int size = 4096;
        SimulatedDisk disk = shortage == "low-separate"
            ? SimulatedDisk.Separate(long.MaxValue, long.MaxValue, long.MaxValue)
            : SimulatedDisk.Shared(long.MaxValue);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(size);
        Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);
        switch (shortage)
        {
            case "low-shared":
                // One byte short of a second copy next to the quarantined one.
                disk.Capacity = MinimumFree + 2 * size - 1;
                break;
            case "low-separate":
                disk.SetCapacity("clean", MinimumFree + size - 1);
                break;
            default:
                disk.UnreadableArea = "clean";
                break;
        }

        var time = new ManualTime();
        Assert.False(await ScanCleanAsync(host, time));

        // Far more retries than scan attempts are allowed, and well past the stuck-job timeout.
        for (int retry = 0; retry < 10; retry++)
        {
            await AssertDeferredAsync(client, fileId, ownerId, pdf);
            time.Now += TimeSpan.FromMinutes(5);
            Assert.Equal(0, await PrepareAsync(host, time));
        }

        // Not due yet: space alone does not start another attempt.
        SimulatedDisk ample = SimulatedDisk.Shared(long.MaxValue);
        using (WebApplicationFactory<Program> early = CreateHost(ample))
        {
            Assert.Equal(0, await PrepareAsync(early, time));
            await AssertDeferredAsync(client, fileId, ownerId, pdf);
        }

        StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);
        Assert.Equal(0, report.TotalResolved);
        await AssertDeferredAsync(client, fileId, ownerId, pdf);
        Assert.Equal(0, Guard(host).ReservedBytes);

        // A restarted process with enough space finishes the promotion without a new scan.
        using WebApplicationFactory<Program> restarted = CreateHost(SimulatedDisk.Shared(
            shortage == "low-shared" ? MinimumFree + 2 * size : long.MaxValue));
        time.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(1, await PrepareAsync(restarted, time));

        FileRecord clean = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.Clean, clean.Status);
        Assert.Equal(FileStorageState.Clean, clean.StorageState);
        Assert.Equal(1, clean.ScanAttemptCount);
        Assert.Null(clean.NextScanAttemptAtUtc);
        Assert.Equal(pdf, File.ReadAllBytes(_context.CleanPath(fileId)));
        Assert.False(File.Exists(_context.QuarantinePath(fileId)));
        List<AuditEvent> audits = await _context.LoadAuditsAsync(fileId);
        Assert.Single(audits, audit => audit.EventType == AuditEventType.ScanClean);
        Assert.DoesNotContain(audits, audit => audit.EventType == AuditEventType.ScanFailed);
    }

    // The new copy needs space next to the original and an older copy, which it replaces.
    [Fact]
    public async Task PromotionNextToAnOlderCopy_WaitsForTheSpaceOfAThirdFile()
    {
        const int size = 4096;
        SimulatedDisk disk = SimulatedDisk.Shared(long.MaxValue);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(size);
        Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);
        File.WriteAllBytes(_context.CleanPath(fileId), pdf);
        disk.Capacity = MinimumFree + 3 * size - 1;
        var time = new ManualTime();

        Assert.False(await ScanCleanAsync(host, time));
        for (int retry = 0; retry < 5; retry++)
        {
            Assert.Equal(FileRecordStatus.Scanning, (await _context.LoadRecordAsync(fileId))!.Status);
            Assert.Equal(pdf, File.ReadAllBytes(_context.QuarantinePath(fileId)));
            Assert.Equal(pdf, File.ReadAllBytes(_context.CleanPath(fileId)));
            Assert.Equal(0, Guard(host).ReservedBytes);
            time.Now += TimeSpan.FromMinutes(5);
            Assert.Equal(0, await PrepareAsync(host, time));
        }

        disk.Capacity = MinimumFree + 3 * size;
        Assert.Equal(1, await PrepareAsync(host, time += TimeSpan.FromMinutes(5)));

        FileRecord clean = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal((FileRecordStatus.Clean, 1), (clean.Status, clean.ScanAttemptCount));
        Assert.Equal(pdf, File.ReadAllBytes(_context.CleanPath(fileId)));
        Assert.False(File.Exists(_context.QuarantinePath(fileId)));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task PromotionRunningOutOfSpaceMidCopy_RemovesThePartialCopy_AndIsDeferred()
    {
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(4096);
        Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);
        var time = new ManualTime();
        StoredFilePromotionObserver outOfSpace = FailingCopy(errno: 28);

        Assert.False(await ScanCleanAsync(host, time, outOfSpace));
        for (int retry = 0; retry < 5; retry++)
        {
            await AssertDeferredAsync(client, fileId, ownerId, pdf);
            Assert.Empty(ListNames(factory.CleanRootPath));
            time.Now += TimeSpan.FromMinutes(5);
            Assert.Equal(0, await PrepareAsync(host, time, outOfSpace));
        }

        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);

        Assert.Equal(1, await PrepareAsync(host, time += TimeSpan.FromMinutes(5)));
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(fileId))!.Status);
        Assert.Equal(pdf, File.ReadAllBytes(_context.CleanPath(fileId)));
    }

    [Fact]
    public async Task Promotion_HoldsItsReservationUntilTheOriginalIsRemoved()
    {
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        using HttpClient client = _context.CreateClient(host);
        Guid fileId = await UploadAcceptedAsync(client, await _context.CreateOwnerAsync(), SizedPdf(4096));
        var reserved = new Dictionary<StoredFilePromotionStep, long>();

        Assert.True(await ScanCleanAsync(
            host,
            new ManualTime(),
            step => reserved[step] = Guard(host).ReservedBytes));

        Assert.Equal(Enum.GetValues<StoredFilePromotionStep>(), reserved.Keys);
        Assert.All(reserved.Values, bytes => Assert.Equal(4096, bytes));
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(fileId))!.Status);
    }

    [Fact]
    public async Task PromotionWithoutACompleteOriginalAtTheEnd_KeepsAndCountsBothFiles()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        using HttpClient client = _context.CreateClient(host);
        byte[] pdf = SizedPdf(4096);
        Guid fileId = await UploadAcceptedAsync(client, await _context.CreateOwnerAsync(), pdf);

        // Another program shortens the original after it was copied, so it is not the uploaded file. It
        // ignores the file lock of the promotion, which .NET does not.
        await ScanCleanAsync(host, new ManualTime(), step =>
        {
            if (step == StoredFilePromotionStep.RemovingOriginal)
            {
                using Process truncate = Process.Start("truncate", ["-s", "100", _context.QuarantinePath(fileId)]);
                truncate.WaitForExit();
                Assert.Equal(0, truncate.ExitCode);
            }
        });

        Assert.Equal(pdf, File.ReadAllBytes(_context.CleanPath(fileId)));
        Assert.Equal(pdf[..100], File.ReadAllBytes(_context.QuarantinePath(fileId)));
        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.ScanFailed, record.Status);
        Assert.NotEqual(FileStorageState.Deleted, record.StorageState);
        Assert.Equal(pdf.Length, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task PromotionFailingMidCopyForAnotherReason_StaysAScanFailure_WithBytesAndCharge()
    {
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        byte[] pdf = SizedPdf(4096);
        Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);

        // EINVAL, which is not known to concern all of storage.
        Assert.True(await ScanCleanAsync(host, new ManualTime(), FailingCopy(errno: 22)));

        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.ScanFailed, record.Status);
        Assert.Equal(ScanFailureCode.StorageError, record.LastScanFailureCode);
        Assert.NotNull(record.NextScanAttemptAtUtc);
        Assert.Equal(pdf, File.ReadAllBytes(_context.QuarantinePath(fileId)));
        Assert.Empty(ListNames(factory.CleanRootPath));
        Assert.Equal(pdf.Length, await _context.GetChargedBytesAsync(ownerId));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task PromotionBlockedByAnExistingCleanFile_NeverDeletesThatFile()
    {
        using WebApplicationFactory<Program> host = CreateHost(SimulatedDisk.Shared(long.MaxValue));
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid fileId = await UploadAcceptedAsync(client, ownerId, SizedPdf(4096));
        string cleanPath = _context.CleanPath(fileId);

        // The final name is taken after the check that it is free, and just before it is used.
        await ScanCleanAsync(host, new ManualTime(), step =>
        {
            if (step == StoredFilePromotionStep.Copied)
            {
                File.WriteAllText(cleanPath, "someone else's bytes");
            }
        });

        Assert.Equal("someone else's bytes", File.ReadAllText(cleanPath));
        Assert.Equal([Path.GetFileName(cleanPath)], ListNames(factory.CleanRootPath));
        Assert.True(File.Exists(_context.QuarantinePath(fileId)));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(fileId))!.Status);
    }

    [Fact]
    public async Task InterruptedCopy_IsRemovedBeforeItsSpaceIsNeededAgain()
    {
        // Room for the original and one copy, but not for an incomplete one as well.
        const int size = 4096;
        SimulatedDisk disk = SimulatedDisk.Shared(MinimumFree + 2 * size);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        Guid ownerId = await _context.CreateOwnerAsync();
        var time = new ManualTime();
        FileRecord record = await InsertScanningAsync(
            ownerId, time.Now.AddHours(-1), ScanAttemptResult.Clean, size);
        WriteFile(_context.QuarantinePath(record.Id), size);
        WriteFile(_context.PromotionPath(record.Id), size - 1);

        Assert.Equal(1, await PrepareAsync(host, time));

        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(record.Id))!.Status);
        Assert.Equal([Path.GetFileName(_context.CleanPath(record.Id))], ListNames(factory.CleanRootPath));
        Assert.Equal(size, await _context.GetChargedBytesAsync(ownerId));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Fact]
    public async Task DeferredPromotion_CanBeDeletedByItsOwner()
    {
        SimulatedDisk disk = SimulatedDisk.Shared(long.MaxValue);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        using HttpClient client = _context.CreateClient(host);
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid fileId = await UploadAcceptedAsync(client, ownerId, SizedPdf(4096));
        disk.Capacity = 0;
        var time = new ManualTime();
        Assert.False(await ScanCleanAsync(host, time));

        HttpResponseMessage delete = await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{fileId}", ownerId);

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        disk.Capacity = long.MaxValue;
        time.Now += TimeSpan.FromHours(1);
        Assert.Equal(0, await PrepareAsync(host, time));
        Assert.Equal(FileRecordStatus.Deleted, (await _context.LoadRecordAsync(fileId))!.Status);
    }

    [Fact]
    public async Task ManyDeferredPromotions_DoNotStarveRecoveryOfOtherFiles()
    {
        // More deferred promotions than one recovery batch, all older than the other work.
        SimulatedDisk disk = SimulatedDisk.Shared(0);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        Guid ownerId = await _context.CreateOwnerAsync();
        var time = new ManualTime();
        for (int index = 0; index < 120; index++)
        {
            FileRecord deferred = await InsertScanningAsync(ownerId, time.Now.AddHours(-2), ScanAttemptResult.Clean);
            WriteFile(_context.QuarantinePath(deferred.Id), 16);
        }

        FileRecord infected = await InsertScanningAsync(ownerId, time.Now.AddHours(-1), ScanAttemptResult.Infected);
        WriteFile(_context.QuarantinePath(infected.Id), 16);
        FileRecord stale = await InsertScanningAsync(ownerId, time.Now.AddHours(-1), result: null);

        await PrepareAsync(host, time);
        await PrepareAsync(host, time);

        Assert.Equal(FileRecordStatus.Infected, (await _context.LoadRecordAsync(infected.Id))!.Status);
        Assert.False(File.Exists(_context.QuarantinePath(infected.Id)));
        Assert.Equal(FileRecordStatus.ScanFailed, (await _context.LoadRecordAsync(stale.Id))!.Status);
    }

    [Fact]
    public async Task DeferredPromotions_StopTheBatch_ButNeverStarveASmallerFile()
    {
        // Only the smallest and youngest file fits.
        const int large = 8192;
        const int small = 1024;
        SimulatedDisk disk = SimulatedDisk.Shared(MinimumFree + 3 * large + 2 * small);
        using WebApplicationFactory<Program> host = CreateHost(disk);
        Guid ownerId = await _context.CreateOwnerAsync();
        var time = new ManualTime();
        var files = new List<Guid>();
        foreach (int size in new[] { large, large, large, small })
        {
            FileRecord record = await InsertScanningAsync(
                ownerId,
                time.Now.AddHours(files.Count - 5),
                ScanAttemptResult.Clean,
                size);
            WriteFile(_context.QuarantinePath(record.Id), size);
            files.Add(record.Id);
        }

        for (int poll = 0; poll < 3; poll++)
        {
            Assert.Equal(0, await PrepareAsync(host, time));
            for (int index = 0; index < files.Count; index++)
            {
                // Each poll tries one file and starts where the previous one stopped.
                FileRecord record = (await _context.LoadRecordAsync(files[index]))!;
                Assert.Equal(index <= poll, record.NextScanAttemptAtUtc is not null);
                Assert.Equal(FileRecordStatus.Scanning, record.Status);
            }
        }

        Assert.Equal(1, await PrepareAsync(host, time));
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(files[3]))!.Status);
    }

    // ------------------------------------------------------------------ warnings

    [Fact]
    public async Task LowSpace_WarnsAtStartupAndOncePerCondition_WhileReadinessStaysHealthy()
    {
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        SimulatedDisk disk = SimulatedDisk.Shared(MinimumFree - 1);
        using WebApplicationFactory<Program> host = CreateHost(
            disk,
            services: services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((level, message) =>
                {
                    if (level >= LogLevel.Warning
                        && message.Contains("free storage space", StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Enqueue(message);
                    }
                })));
        using HttpClient client = _context.CreateClient(host);
        string startup = Assert.Single(warnings);
        Assert.Contains("UploadsAccepted=False, CleanFilesFinished=False", startup, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        Guid ownerId = await _context.CreateOwnerAsync();
        var time = new ManualTime();
        for (int index = 0; index < 3; index++)
        {
            await AssertCapacityProblemAsync(await _context.UploadAsync(client, ownerId, SizedPdf(1024)));
            FileRecord waiting = await InsertScanningAsync(ownerId, time.Now.AddHours(-1), ScanAttemptResult.Clean);
            WriteFile(_context.QuarantinePath(waiting.Id), 16);
        }

        for (int poll = 0; poll < 3; poll++)
        {
            await PrepareAsync(host, time);
        }

        Assert.Single(warnings, message => message.StartsWith("Upload was rejected", StringComparison.Ordinal));
        Assert.Single(warnings, message => message.StartsWith("Promotion of", StringComparison.Ordinal));
        Assert.Equal(3, warnings.Count);
        Assert.DoesNotContain(warnings, message =>
            message.Contains(factory.StorageRootPath, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ real separate devices

    [Fact]
    public async Task RealSeparateDevices_UploadAndPromotionCopyTheBytes_AndReleaseEverything()
    {
        const string sharedMemory = "/dev/shm";
        var realProbe = new StorageSpaceProbe();
        if (!OperatingSystem.IsLinux()
            || !Directory.Exists(sharedMemory)
            || realProbe.Read(sharedMemory).FilesystemId == realProbe.Read(factory.StorageRootPath).FilesystemId
            || realProbe.Read(sharedMemory).AvailableBytes < 64 * MiB)
        {
            return;
        }

        // Quarantine is on another device than temp and clean, so both moves are real copies.
        string root = Path.Combine(factory.StorageRootPath, $"cross-device-{Guid.NewGuid():N}");
        string otherDevice = Path.Combine(sharedMemory, $"filesentry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(otherDevice);
        Directory.CreateSymbolicLink(Path.Combine(root, "quarantine"), otherDevice);
        MarkStorage(factory, root);
        try
        {
            using WebApplicationFactory<Program> host = CreateHost(
                probe: null,
                configuration: new()
                {
                    ["Storage:RootPath"] = root,
                    ["StorageCapacity:MinimumFreeBytes"] = (10 * MiB).ToString()
                });
            using HttpClient client = _context.CreateClient(host);
            Guid ownerId = await _context.CreateOwnerAsync();
            byte[] pdf = SizedPdf((int)(3 * MiB));

            Guid fileId = await UploadAcceptedAsync(client, ownerId, pdf);

            string stored = Assert.Single(StoredFiles(otherDevice));
            Assert.Equal(SHA256.HashData(pdf), SHA256.HashData(File.ReadAllBytes(stored)));
            Assert.Empty(ListNames(Path.Combine(root, "temp")));
            Assert.True(await ScanCleanAsync(host, new ManualTime()));
            Assert.Empty(StoredFiles(otherDevice));
            Assert.Equal(pdf, File.ReadAllBytes(Path.Combine(root, "clean", Path.GetFileName(stored))));
            Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(fileId))!.Status);
            Assert.Equal(0, Guard(host).ReservedBytes);
        }
        finally
        {
            Directory.Delete(otherDevice, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    // ------------------------------------------------------------------ helpers

    // A null probe keeps the real one.
    private WebApplicationFactory<Program> CreateHost(
        IStorageSpaceProbe? probe,
        long maximumTotalBytes = 0,
        Dictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? services = null,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, target) =>
            {
                target.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["StorageCapacity:MinimumFreeBytes"] = MinimumFree.ToString(),
                    ["StorageCapacity:MaximumTotalBytes"] = maximumTotalBytes.ToString()
                });
                target.AddInMemoryCollection(configuration ?? []);
            });
            builder.ConfigureTestServices(target =>
            {
                if (probe is SimulatedDisk disk)
                {
                    disk.StorageRoot = factory.StorageRootPath;
                }

                if (probe is not null)
                {
                    target.AddSingleton(probe);
                }

                services?.Invoke(target);
                target.ConfigureDbContext<FileSentryDbContext>(options =>
                    options.AddInterceptors(interceptors));
            });
        });

    // Pauses the listing of the stored files when it looks up their records.
    private static CommandPauseInterceptor PauseListing(Action? onListing = null) => new(command =>
    {
        bool matches = command.CommandText.Contains("\"StorageName\" = ANY", StringComparison.Ordinal);
        if (matches)
        {
            onListing?.Invoke();
        }

        return matches;
    });

    private static async Task ReserveAsync(WebApplicationFactory<Program> host, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        using StorageCapacityGuard.Reservation reservation = await scope.ServiceProvider
            .GetRequiredService<StorageCapacityService>()
            .ReserveUploadAsync("correlation", cancellationToken);
    }

    private static StorageCapacityGuard Guard(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<StorageCapacityGuard>();

    private Task<HttpResponseMessage> StartUploadAsync(HttpClient client, Guid ownerId, HttpContent content) =>
        _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", ownerId, content);

    private async Task<Guid> UploadAcceptedAsync(HttpClient client, Guid ownerId, byte[] pdf)
    {
        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, pdf);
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

    private IEnumerable<long> TempLengths() =>
        StoredFiles(factory.TempRootPath).Select(path => new FileInfo(path).Length);

    private async Task SeedChargedBytesAsync(long sizeBytes)
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(),
            FileRecordStatus.Clean,
            FileStorageState.Clean);
        record.SizeBytes = sizeBytes;
        await _context.InsertAsync(record);
    }

    private async Task<FileRecord> InsertScanningAsync(
        Guid ownerId,
        DateTimeOffset startedAtUtc,
        ScanAttemptResult? result,
        long sizeBytes = 16)
    {
        FileRecord record = NewRecord(
            ownerId,
            FileRecordStatus.Scanning,
            FileStorageState.Quarantine,
            sizeBytes,
            startedAtUtc);
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = startedAtUtc;
        record.ActiveScanAttemptId = Guid.NewGuid();
        await _context.InsertAsync(record, new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = startedAtUtc,
            CompletedAtUtc = result is null ? null : startedAtUtc,
            Result = result ?? ScanAttemptResult.InProgress
        });
        return record;
    }

    private async Task<long> GetTotalChargedBytesAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .Where(record => record.StorageState != FileStorageState.Deleted)
            .SumAsync(record => record.SizeBytes);
    }

    private async Task AssertNothingStoredAsync(Guid ownerId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .AnyAsync(record => record.OwnerId == ownerId
                && record.StorageState != FileStorageState.Deleted));
    }

    private static async Task<int> AssertAcceptedOrRejectedAsync(HttpResponseMessage[] responses)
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
                await AssertCapacityProblemAsync(response);
            }
        }

        return accepted;
    }

    private static async Task AssertCapacityProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.InsufficientStorage, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument problem = JsonDocument.Parse(body);
        Assert.Equal(CapacityExceededCode, problem.RootElement.GetProperty("code").GetString());
        // The same text for every cause, without any number or path.
        Assert.Equal(
            "The service cannot store more files at the moment.",
            problem.RootElement.GetProperty("detail").GetString());
    }

    // Still being processed, not downloadable, charged, and with its only copy in quarantine.
    private async Task AssertDeferredAsync(HttpClient client, Guid fileId, Guid ownerId, byte[] pdf)
    {
        FileRecord record = (await _context.LoadRecordAsync(fileId))!;
        Assert.Equal(FileRecordStatus.Scanning, record.Status);
        Assert.Equal(FileStorageState.Quarantine, record.StorageState);
        Assert.Equal(1, record.ScanAttemptCount);
        Assert.NotNull(record.NextScanAttemptAtUtc);
        Assert.Equal(pdf, File.ReadAllBytes(_context.QuarantinePath(fileId)));
        Assert.False(File.Exists(_context.CleanPath(fileId)));
        Assert.Equal(pdf.Length, await _context.GetChargedBytesAsync(ownerId));
        HttpResponseMessage download = await _context.SendAsync(
            client, HttpMethod.Get, $"/api/v1/files/{fileId}/download", ownerId);
        Assert.Equal(HttpStatusCode.Conflict, download.StatusCode);
        Assert.Equal("FILE_NOT_CLEAN", await ReadProblemCodeAsync(download));
    }

    // Claims the oldest pending file and completes its scan as clean. Returns whether the
    // record reached a final state.
    private static async Task<bool> ScanCleanAsync(
        WebApplicationFactory<Program> host,
        ManualTime time,
        StoredFilePromotionObserver? observer = null)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        FileScanWorkflowService workflow = CreateWorkflow(scope, time, observer);
        FileScanJob job = await workflow.TryClaimNextAsync(default)
            ?? throw new InvalidOperationException("No file was claimable.");
        return await workflow.CompleteAndFinalizeAsync(job, ClamAvScanResult.Clean(), default);
    }

    private static async Task<int> PrepareAsync(
        WebApplicationFactory<Program> host,
        ManualTime time,
        StoredFilePromotionObserver? observer = null)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        return await CreateWorkflow(scope, time, observer).PrepareDurableWorkAsync(default);
    }

    private static FileScanWorkflowService CreateWorkflow(
        AsyncServiceScope scope,
        ManualTime time,
        StoredFilePromotionObserver? observer) =>
        ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
            scope.ServiceProvider,
            Options.Create(new ScannerWorkerOptions { MaximumAttempts = 2 }),
            time,
            observer ?? (_ => { }));

    // Fails after a block of the copy was written.
    private static StoredFilePromotionObserver FailingCopy(int errno) => step =>
    {
        if (step == StoredFilePromotionStep.Copying)
        {
            throw new IOException("Simulated copy failure.", errno);
        }
    };

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public static ManualTime operator +(ManualTime time, TimeSpan duration)
        {
            time.Now += duration;
            return time;
        }
    }

    // Capacities are in bytes per filesystem; the bytes really stored in its areas are used.
    private sealed class SimulatedDisk : IStorageSpaceProbe
    {
        private readonly Dictionary<string, (string Filesystem, long Capacity)> _areas = [];

        public string StorageRoot { get; set; } = string.Empty;

        public string? UnreadableArea { get; set; }

        public long Capacity
        {
            set
            {
                foreach (string area in _areas.Keys.ToArray())
                {
                    SetCapacity(area, value);
                }
            }
        }

        public static SimulatedDisk Shared(long capacity) =>
            Create(("shared", capacity), ("shared", capacity), ("shared", capacity));

        public static SimulatedDisk Separate(long temp, long quarantine, long clean) =>
            Create(("temp", temp), ("quarantine", quarantine), ("clean", clean));

        public void SetCapacity(string area, long capacity) =>
            _areas[area] = (_areas[area].Filesystem, capacity);

        public StorageSpace Read(string directoryPath)
        {
            string area = Path.GetFileName(directoryPath);
            if (area == UnreadableArea)
            {
                throw new IOException($"Unreadable: {directoryPath}");
            }

            (string filesystem, long capacity) = _areas[area];
            long used = _areas
                .Where(entry => entry.Value.Filesystem == filesystem)
                .Sum(entry => new DirectoryInfo(Path.Combine(StorageRoot, entry.Key))
                    .EnumerateFiles()
                    .Where(file => file.Name != StorageMarker.FileName)
                    .Sum(file => file.Exists ? file.Length : 0));
            return new StorageSpace(filesystem, capacity - used);
        }

        private static SimulatedDisk Create(
            (string, long) temp,
            (string, long) quarantine,
            (string, long) clean)
        {
            var disk = new SimulatedDisk();
            disk._areas["temp"] = temp;
            disk._areas["quarantine"] = quarantine;
            disk._areas["clean"] = clean;
            return disk;
        }
    }

    // Raises the exception of a full disk after the temp file was written and validated.
    private sealed class DiskFullInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)
                ? throw new IOException("Simulated full disk.", 28)
                : ValueTask.FromResult(result);
    }

    // Serves the first bytes of a body, then blocks until the read is cancelled.
    private sealed class StallingStream(byte[] bytes, int stallAt) : Stream
    {
        private readonly TaskCompletionSource _stalled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public Task Stalled => _stalled.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position == stallAt)
            {
                _stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            int count = Math.Min(buffer.Length, stallAt - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
