using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Active uploads must never lose their temp or quarantine bytes to maintenance, however old
// the file's mtime looks. Each test pauses a real HTTP upload at one stage of its lifetime,
// backdates the bytes far beyond MinimumAge, runs Enforce maintenance from another host
// (separate ActiveUploadRegistry, so only OS file locks protect the upload, like a second
// process) and from the upload's own host (registry plus locks), then completes the upload.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ActiveUploadMaintenanceTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int UploadSize = 256 * 1024;

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task UploadPausedMidStream_TempFileIsKept_AndUploadCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost();
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        MultipartBody body = MultipartBody.Create(pdf);
        // Well past the 64 KiB writer buffer, so part of the file is already on disk.
        GatedContent content = body.ToGatedContent(body.FileStart + (160 * 1024));
        Task<HttpResponseMessage> upload = StartUploadAsync(client, ownerId, content);

        try
        {
            await content.Sent.WaitAsync(TimeSpan.FromSeconds(30));
            string tempPath = await WaitForSingleTempFileAsync(path =>
                new FileInfo(path).Length > 0 && CountOpenHandles(path) == 2);
            // The writer and the lease are both open while streaming.
            Assert.InRange(new FileInfo(tempPath).Length, 1, UploadSize - 1);
            SetAge(tempPath, Old);

            await AssertTempUploadSurvivesAsync(tempPath, uploadHost);
            Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        }
        finally
        {
            content.Release();
        }

        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Fact]
    public async Task UploadPausedAfterStreamingBeforeValidation_TempFileIsKept_AndUploadCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost();
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        // The body is held inside a trailing non-file field: the file section is complete and
        // its writer closed, but the request has not ended, so validation has not started.
        MultipartBody body = MultipartBody.Create(pdf, withTrailingField: true);
        GatedContent content = body.ToGatedContent(body.TrailingFieldValueStart + 4);
        Task<HttpResponseMessage> upload = StartUploadAsync(client, ownerId, content);

        try
        {
            await content.Sent.WaitAsync(TimeSpan.FromSeconds(30));
            // Only the lease handle remains: the mtime no longer changes from here on.
            string tempPath = await WaitForSingleTempFileAsync(path =>
                new FileInfo(path).Length == UploadSize && CountOpenHandles(path) == 1);
            SetAge(tempPath, Old);

            await AssertTempUploadSurvivesAsync(tempPath, uploadHost);
        }
        finally
        {
            content.Release();
        }

        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Fact]
    public async Task UploadPausedAfterValidation_TempFileIsKept_AndUploadCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        long ownerKey = StorageQuotaPolicy.GetOwnerLockKey(ownerId);
        // Format validation has completed; the transaction is about to request the owner lock.
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)
            && CommandPauseInterceptor.HasParameter(command, ownerKey));
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost(pause);
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, pdf);

        try
        {
            await pause.Gate.WaitUntilReachedAsync();
            string tempPath = await WaitForSingleTempFileAsync(path => CountOpenHandles(path) == 1);
            Assert.Equal(UploadSize, new FileInfo(tempPath).Length);
            SetAge(tempPath, Old);

            await AssertTempUploadSurvivesAsync(tempPath, uploadHost);
        }
        finally
        {
            pause.Gate.Release();
        }

        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Fact]
    public async Task UploadBlockedOnOwnerQuotaLock_TempFileIsKept_AndUploadCompletesWhenLockIsReleased()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        long ownerKey = StorageQuotaPolicy.GetOwnerLockKey(ownerId);
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost();
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        await using DatabaseSession ownerLock = await _context.OpenSessionAsync();
        await ownerLock.BeginAsync();
        await ownerLock.ExecuteAsync("SELECT pg_advisory_xact_lock(@key)", ("key", ownerKey));

        Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, pdf);
        await _context.WaitForAdvisoryLockAsync(ownerKey, granted: false);
        string tempPath = await WaitForSingleTempFileAsync(path => CountOpenHandles(path) == 1);
        SetAge(tempPath, Old);

        await AssertTempUploadSurvivesAsync(tempPath, uploadHost);
        Assert.False(upload.IsCompleted);

        await ownerLock.CommitAsync();
        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Fact]
    public async Task UploadHoldingFileLockBeforeInsert_TempFileIsKept_AndUploadCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("INSERT INTO \"FileRecords\"", StringComparison.Ordinal));
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost(pause);
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, pdf);

        try
        {
            Guid fileId = await pause.Gate.WaitUntilReachedAsync()
                ?? throw new InvalidOperationException("The pending record was not tracked.");
            // Both the owner and the per-file lock are held; the bytes are still in temp.
            Assert.Equal(1, await _context.CountAdvisoryLocksAsync(StorageLockKeys.GetFileKey(fileId), granted: true));
            Assert.False(File.Exists(_context.QuarantinePath(fileId)));
            string tempPath = await WaitForSingleTempFileAsync(path => CountOpenHandles(path) == 1);
            SetAge(tempPath, Old);

            await AssertTempUploadSurvivesAsync(tempPath, uploadHost);
        }
        finally
        {
            pause.Gate.Release();
        }

        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Fact]
    public async Task UploadPausedBeforeCommit_QuarantineBytesAreInFlight_AndUploadCompletes()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        var pause = new CommitPauseInterceptor();
        using WebApplicationFactory<Program> uploadHost = CreateUploadHost(pause);
        using HttpClient client = _context.CreateClient(uploadHost);
        byte[] pdf = SizedPdf(UploadSize);
        Task<HttpResponseMessage> upload = _context.UploadAsync(client, ownerId, pdf);

        try
        {
            Guid fileId = await pause.Gate.WaitUntilReachedAsync()
                ?? throw new InvalidOperationException("The upload was not identified.");
            string quarantinePath = _context.QuarantinePath(fileId);
            Assert.True(File.Exists(quarantinePath));
            Assert.Empty(ListNames(factory.TempRootPath));
            SetAge(quarantinePath, Old);

            foreach (IServiceProvider services in new[] { factory.Services, uploadHost.Services })
            {
                foreach (bool enforce in new[] { false, true })
                {
                    StorageMaintenanceReport report = enforce
                        ? await _context.EnforceAsync(services: services)
                        : await _context.ReportAsync(services: services);

                    Assert.True(report.LockAcquired);
                    Assert.Equal(1, report.Detected(StorageFinding.InFlightEntry));
                    Assert.Equal(0, report.Detected(StorageFinding.OrphanedFile));
                    Assert.Equal(0, report.TotalResolved);
                    Assert.True(File.Exists(quarantinePath));
                    Assert.Equal(UploadSize, new FileInfo(quarantinePath).Length);
                }
            }

            Assert.Empty(await _context.LoadAuditsAsync(fileId));
            Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        }
        finally
        {
            pause.Gate.Release();
        }

        await AssertAcceptedAndChargedAsync(await upload.WaitAsync(TimeSpan.FromSeconds(30)), ownerId, pdf);
    }

    [Theory]
    [InlineData(FileAccess.Read, FileShare.Read)]
    [InlineData(FileAccess.Write, FileShare.Read)]
    [InlineData(FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)]
    public async Task UnregisteredTempFile_HeldOpenByAnotherProcessHandle_IsKeptUntilClosed(
        FileAccess access,
        FileShare share)
    {
        string tempPath = WriteFile(_context.NewTempPath(), 32);
        StorageMaintenanceReport held;
        using (File.OpenHandle(tempPath, FileMode.Open, access, share))
        {
            SetAge(tempPath, Old);
            held = await _context.EnforceAsync();
            Assert.True(File.Exists(tempPath));
        }

        Assert.Equal(1, held.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, held.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(0, held.TotalResolved);

        StorageMaintenanceReport released = await _context.EnforceAsync();

        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(0, released.Detected(StorageFinding.InFlightEntry));
        Assert.False(File.Exists(tempPath));
        Assert.Empty(await _context.LoadAuditsAsync());
    }

    [Fact]
    public async Task RegisteredTempName_WithoutAnyOpenHandle_IsKeptByTheRegistryAlone()
    {
        string tempPath = WriteFile(_context.NewTempPath(), 32, Old);
        var registry = factory.Services.GetRequiredService<ActiveUploadRegistry>();

        using (registry.Register(Path.GetFileName(tempPath)))
        {
            StorageMaintenanceReport registered = await _context.EnforceAsync();

            Assert.Equal(1, registered.Detected(StorageFinding.InFlightEntry));
            Assert.Equal(0, registered.Detected(StorageFinding.ExpiredTempFile));
            Assert.Equal(0, registered.TotalResolved);
            Assert.True(File.Exists(tempPath));
        }

        StorageMaintenanceReport released = await _context.EnforceAsync();

        Assert.Equal(1, released.Resolved(StorageFinding.ExpiredTempFile));
        Assert.False(File.Exists(tempPath));
    }

    [Fact]
    public async Task TempNameCollision_FailsTheUpload_AndNeverTouchesTheExistingFile()
    {
        // Force the generated temp name onto a file this request did not create. CreateNew
        // must fail, and no cleanup path may delete or modify the existing file.
        Guid collidingId = Guid.NewGuid();
        string existingPath = Path.Combine(
            factory.TempRootPath,
            $"{collidingId:N}{StoragePathProvider.TempNameSuffix}");
        byte[] existingBytes = RandomNumberGenerator.GetBytes(64);
        File.WriteAllBytes(existingPath, existingBytes);
        Guid ownerId = await _context.CreateOwnerAsync();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<TempIdentifierSource>(() => collidingId)));
        using HttpClient client = _context.CreateClient(host);

        HttpResponseMessage response = await _context.UploadAsync(client, ownerId, SizedPdf(4096));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("UPLOAD_FAILED", await ReadProblemCodeAsync(response));
        Assert.Equal(existingBytes, File.ReadAllBytes(existingPath));
        Assert.Equal(Path.GetFileName(existingPath), Assert.Single(ListNames(factory.TempRootPath)));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, await _context.GetChargedBytesAsync(ownerId));
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Secure file ingestion failed (IOException). ErrorCode=UPLOAD_FAILED",
            StringComparison.Ordinal));
        File.Delete(existingPath);
    }

    [Fact]
    public async Task ExpiredTempFifo_IsKeptAsUnverifiable_AndDoesNotStallTheRun()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // A FIFO reads as a zero-length regular file through the framework attributes; the
        // exclusive probe must neither block on it nor treat it as an abandoned upload.
        string fifoPath = _context.NewTempPath();
        CreateFifo(fifoPath);
        SetAge(fifoPath, Old);

        Task<StorageMaintenanceReport> run = _context.EnforceAsync();
        Task completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.Same(run, completed);
        StorageMaintenanceReport report = await run;
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableEntry));
        Assert.True(File.Exists(fifoPath));
        File.Delete(fifoPath);
    }

    [Fact]
    public async Task SpecialFilesWithGeneratedNames_AreReported_AndNeverRemoved()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // FIFOs carrying valid generated names in every area, old enough to act on and with
        // no record: they are reported as unverifiable, never unlinked or opened.
        string[] fifos =
        [
            _context.NewTempPath(),
            _context.QuarantinePath(Guid.NewGuid()),
            _context.CleanPath(Guid.NewGuid())
        ];
        foreach (string fifo in fifos)
        {
            CreateFifo(fifo);
            SetAge(fifo, Old);
        }

        StorageMaintenanceReport report = await _context.EnforceAsync();

        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(3, report.Detected(StorageFinding.UnverifiableEntry));
        Assert.Equal(0, report.Detected(StorageFinding.OrphanedFile));
        Assert.All(fifos, fifo => Assert.True(File.Exists(fifo)));
        Assert.Empty(await _context.LoadAuditsAsync());
        foreach (string fifo in fifos)
        {
            File.Delete(fifo);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileLockingDisabled_TempRetentionFailsClosed_WhileOtherPassesStillRun(
        bool viaAppContextSwitch)
    {
        // Process-wide settings: safe because this collection never runs in parallel. They only
        // change what StorageInspector reports; the runtime cached its own locking decision.
        const string SwitchName = "System.IO.DisableFileLocking";
        const string VariableName = "DOTNET_SYSTEM_IO_DISABLEFILELOCKING";
        string tempPath = WriteFile(_context.NewTempPath(), 32, Old);
        Guid orphanId = Guid.NewGuid();
        string orphanPath = WriteFile(_context.QuarantinePath(orphanId), 8, Old);
        bool hadSwitch = AppContext.TryGetSwitch(SwitchName, out bool previousSwitch);
        string? previousVariable = Environment.GetEnvironmentVariable(VariableName);
        StorageMaintenanceReport report;
        try
        {
            if (viaAppContextSwitch)
            {
                AppContext.SetSwitch(SwitchName, true);
            }
            else
            {
                Environment.SetEnvironmentVariable(VariableName, "true");
            }

            Assert.True(StorageInspector.IsFileLockingDisabled());
            report = await _context.EnforceAsync();
        }
        finally
        {
            AppContext.SetSwitch(SwitchName, hadSwitch && previousSwitch);
            Environment.SetEnvironmentVariable(VariableName, previousVariable);
        }

        Assert.False(StorageInspector.IsFileLockingDisabled());
        Assert.True(File.Exists(tempPath));
        Assert.Equal(1, report.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(0, report.Resolved(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, report.Detected(StorageFinding.UnverifiableEntry));
        // Quarantine coordination uses database locks, not file locks, so it still converges.
        Assert.Equal(1, report.Resolved(StorageFinding.OrphanedFile));
        Assert.False(File.Exists(orphanPath));
        Assert.Contains(factory.LogMessages, message => message.StartsWith(
            "Temp file retention is report-only because .NET file locking is disabled.",
            StringComparison.Ordinal));

        StorageMaintenanceReport enabled = await _context.EnforceAsync();
        Assert.Equal(1, enabled.Resolved(StorageFinding.ExpiredTempFile));
        Assert.False(File.Exists(tempPath));
    }

    private WebApplicationFactory<Program> CreateUploadHost(params IInterceptor[] interceptors) =>
        _context.WithInterceptors(interceptors);

    private Task<HttpResponseMessage> StartUploadAsync(HttpClient client, Guid ownerId, HttpContent content) =>
        Task.Run(() => _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", ownerId, content));

    private async Task<string> WaitForSingleTempFileAsync(Func<string, bool> ready)
    {
        string? found = null;
        await WaitUntilAsync(
            () =>
            {
                string[] files = Directory.GetFiles(factory.TempRootPath);
                found = files.Length == 1 && ready(files[0]) ? files[0] : null;
                return found is not null;
            },
            "the upload's temp file reached the expected state",
            () => string.Join(",", Directory.GetFiles(factory.TempRootPath).Select(path =>
                $"length {new FileInfo(path).Length}, handles {CountOpenHandles(path)}")));
        return found!;
    }

    // Runs Enforce maintenance as another process (only OS locks visible) and as the upload's
    // own process (registry and locks visible). Neither may remove or alter the temp file.
    private async Task AssertTempUploadSurvivesAsync(string tempPath, WebApplicationFactory<Program> uploadHost)
    {
        long length = new FileInfo(tempPath).Length;

        StorageMaintenanceReport otherProcess = await _context.EnforceAsync();

        Assert.True(otherProcess.LockAcquired);
        Assert.True(File.Exists(tempPath));
        Assert.Equal(1, otherProcess.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, otherProcess.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(0, otherProcess.TotalResolved);

        StorageMaintenanceReport sameProcess = await _context.EnforceAsync(services: uploadHost.Services);

        Assert.True(File.Exists(tempPath));
        Assert.Equal(0, sameProcess.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(1, sameProcess.Detected(StorageFinding.InFlightEntry));
        Assert.Equal(0, sameProcess.TotalResolved);
        Assert.Equal(length, new FileInfo(tempPath).Length);
        Assert.Empty(await _context.LoadAuditsAsync());
    }

    private async Task AssertAcceptedAndChargedAsync(HttpResponseMessage response, Guid ownerId, byte[] pdf)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        FileUploadResponse upload = await response.Content.ReadFromJsonAsync<FileUploadResponse>()
            ?? throw new InvalidOperationException("Upload response was empty.");
        // The hash proves the temp bytes were not altered while the upload was paused.
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(pdf)), upload.Sha256);
        Assert.Equal(pdf.Length, upload.SizeBytes);
        Assert.Equal(pdf.Length, await _context.GetChargedBytesAsync(ownerId));
        string quarantinePath = _context.QuarantinePath(upload.FileId);
        Assert.Equal(pdf.Length, new FileInfo(quarantinePath).Length);
        Assert.Empty(ListNames(factory.TempRootPath));

        // Once committed, the bytes are owned by a charged record, however old they look.
        SetAge(quarantinePath, Old);
        StorageMaintenanceReport after = await _context.EnforceAsync();
        Assert.Equal(0, after.TotalResolved);
        Assert.True(File.Exists(quarantinePath));
        Assert.Equal(pdf.Length, await _context.GetChargedBytesAsync(ownerId));
        await _context.AssertNoUnchargedRetainedBytesAsync();
    }
}
