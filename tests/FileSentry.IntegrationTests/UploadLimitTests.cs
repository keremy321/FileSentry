using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The limits on how much reserved capacity one owner's unfinished uploads can hold, and for how
// long. Uploads are paused with gates and the receive timeout is fired by the test, so nothing
// here depends on real time.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class UploadLimitTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const long UploadReservation = StorageCapacityGuard.UploadReservationBytes;

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ------------------------------------------------------------------ concurrent uploads

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentUploads_AreLimitedPerOwner_BeforeReservingCapacity(bool serviceIdentity)
    {
        // Room for exactly the uploads that are allowed, so a third one that tried to reserve
        // capacity before the limit was checked would get 507 instead of 429.
        var probe = new SwitchableProbe
        {
            Available = StorageCapacityOptions.DefaultMinimumFreeBytes
                + (2 * UploadReservation)
                + FileIngestionService.MaximumFileSizeBytes
        };
        using WebApplicationFactory<Program> host = CreateHost(
            concurrentUploads: 2,
            services: services => services.AddSingleton<IStorageSpaceProbe>(probe));
        using HttpClient client = _context.CreateClient(host);
        Guid owner = serviceIdentity ? factory.ServiceId : await _context.CreateOwnerAsync();
        Guid otherOwner = await _context.CreateOwnerAsync();
        Task<HttpResponseMessage> Send(HttpContent content) => serviceIdentity
            ? SendAsServiceAsync(client, content)
            : _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, content);
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent[] held = [body.ToGatedContent(body.FileStart + 1), body.ToGatedContent(body.FileStart + 1)];
        Task<HttpResponseMessage>[] uploads = [.. held.Select(Send)];
        try
        {
            await WaitUntilAsync(
                () => Guard(host).ReservedBytes == 2 * UploadReservation,
                "both uploads hold their reservation");

            // The rest of this body is never sent, so the response did not wait for it.
            GatedContent unread = body.ToGatedContent(body.FileStart + 1);
            try
            {
                await AssertProblemAsync(
                    await Send(unread).WaitAsync(TimeSpan.FromSeconds(20)),
                    HttpStatusCode.TooManyRequests,
                    FileIngestionService.ConcurrencyLimitedCode);
            }
            finally
            {
                unread.Release();
            }

            Assert.Equal(2 * UploadReservation, Guard(host).ReservedBytes);
            probe.Available = long.MaxValue;
            Assert.Equal(
                HttpStatusCode.Accepted,
                (await _context.UploadAsync(client, otherOwner, SizedPdf(4096))).StatusCode);
        }
        finally
        {
            foreach (GatedContent content in held)
            {
                content.Release();
            }
        }

        Assert.All(
            await Task.WhenAll(uploads),
            response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(body.ToContent())).StatusCode);
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    [Theory]
    [InlineData("accepted", HttpStatusCode.Accepted)]
    [InlineData("signature", HttpStatusCode.BadRequest)]
    [InlineData("too-large", HttpStatusCode.RequestEntityTooLarge)]
    [InlineData("quota", HttpStatusCode.Conflict)]
    [InlineData("capacity", HttpStatusCode.InsufficientStorage)]
    [InlineData("commit", HttpStatusCode.InternalServerError)]
    [InlineData("cancelled", null)]
    public async Task UploadSlot_IsFreedExactlyOnce_WhenTheUploadEnds(string outcome, HttpStatusCode? expected)
    {
        Guid owner = await _context.CreateOwnerAsync();
        var probe = new SwitchableProbe { Available = outcome == "capacity" ? 0 : long.MaxValue };
        using WebApplicationFactory<Program> host = CreateHost(
            concurrentUploads: 1,
            services: services => services.AddSingleton<IStorageSpaceProbe>(probe),
            interceptors: outcome == "commit"
                ? [new CommitFaultInterceptor(CommitFault.RollBackThenFail)]
                : []);
        using HttpClient client = _context.CreateClient(host);
        if (outcome == "quota")
        {
            await _context.InsertAsync(NewRecord(
                owner,
                Api.Domain.Files.FileRecordStatus.Clean,
                Api.Domain.Files.FileStorageState.Clean,
                sizeBytes: 1024));
            await SetRecordSizeAsync(owner, 1024L * 1024 * 1024);
        }

        if (expected is null)
        {
            await CancelUploadAsync(host, owner);
        }
        else
        {
            byte[] file = outcome switch
            {
                "signature" => new byte[64],
                "too-large" => SizedPdf((int)FileIngestionService.MaximumFileSizeBytes + 1),
                _ => SizedPdf(4096)
            };
            Assert.Equal(expected, (await _context.UploadAsync(client, owner, file)).StatusCode);
        }

        // One slot is free again, and only one.
        probe.Available = long.MaxValue;
        await SetRecordSizeAsync(owner, 1);
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        GatedContent held = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> upload =
            _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, held);
        try
        {
            await WaitUntilAsync(
                () => Guard(host).ReservedBytes == UploadReservation,
                "the next upload was admitted");
            await AssertProblemAsync(
                await _context.UploadAsync(client, owner, SizedPdf(4096)),
                HttpStatusCode.TooManyRequests,
                FileIngestionService.ConcurrencyLimitedCode);
        }
        finally
        {
            held.Release();
        }

        Assert.Equal(HttpStatusCode.Accepted, (await upload).StatusCode);
    }

    // ------------------------------------------------------------------ receive timeout

    [Fact]
    public async Task ReceiveTimeout_RejectsTheUpload_AndLeavesNothingBehind()
    {
        var time = new ReceiveTimeoutControl();
        using WebApplicationFactory<Program> host = CreateHost(concurrentUploads: 1, time);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();
        MultipartBody body = MultipartBody.Create(SizedPdf(256 * 1024));
        GatedContent stalled = body.ToGatedContent(body.FileStart + (160 * 1024));
        Task<HttpResponseMessage> upload =
            _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, stalled);
        try
        {
            await WaitUntilAsync(
                () => StoredFiles(factory.TempRootPath).Select(path => new FileInfo(path)).Any(file => file.Length > 0),
                "the upload is writing its temp file");

            time.Fire();

            await AssertProblemAsync(
                await upload.WaitAsync(TimeSpan.FromSeconds(20)),
                HttpStatusCode.RequestTimeout,
                FileIngestionService.ReceiveTimeoutCode);
        }
        finally
        {
            stalled.Release();
        }

        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, Guard(host).Uncharged.CurrentBytes);
        Assert.Equal(0, await _context.GetChargedBytesAsync(owner));
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, owner, SizedPdf(4096))).StatusCode);
    }

    // A client must not hold its slot by stalling after the file: inside a later form field, or
    // after the closing boundary without ending the request body.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiveTimeout_CoversTheBodyAfterTheFile(bool insideField)
    {
        const int size = 4096;
        var time = new ReceiveTimeoutControl();
        using WebApplicationFactory<Program> host = CreateHost(concurrentUploads: 1, time);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();
        MultipartBody body = MultipartBody.Create(SizedPdf(size), withTrailingField: insideField);
        GatedContent stalled = body.ToGatedContent(
            insideField ? body.TrailingFieldValueStart + 4 : body.Bytes.Length);
        Task<HttpResponseMessage> upload =
            _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, stalled);
        try
        {
            await stalled.Sent.WaitAsync(TimeSpan.FromSeconds(20));
            // Only the lease handle is left once the file part is complete and its writer closed.
            await WaitUntilAsync(
                () => StoredFiles(factory.TempRootPath).Select(path => new FileInfo(path))
                    .Any(file => file.Length == size && CountOpenHandles(file.FullName) == 1),
                "the file part was received");

            time.Fire();

            await AssertProblemAsync(
                await upload.WaitAsync(TimeSpan.FromSeconds(20)),
                HttpStatusCode.RequestTimeout,
                FileIngestionService.ReceiveTimeoutCode);
        }
        finally
        {
            stalled.Release();
        }

        Assert.Empty(ListNames(factory.TempRootPath));
        Assert.Empty(ListNames(factory.QuarantineRootPath));
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Equal(0, await _context.GetChargedBytesAsync(owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveTimeout_EndsWithTheBody_AndNeverCancelsTheTransactionOrCommit(bool beforeCommit)
    {
        var time = new ReceiveTimeoutControl();
        var commit = new CommitPauseInterceptor();
        var command = new CommandPauseInterceptor(candidate =>
            candidate.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal));
        using WebApplicationFactory<Program> host = CreateHost(
            concurrentUploads: 1,
            time,
            interceptors: beforeCommit ? commit : command);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();
        const int size = 4096;
        Task<HttpResponseMessage> upload = _context.UploadAsync(client, owner, SizedPdf(size));
        PauseGate gate = beforeCommit ? commit.Gate : command.Gate;
        try
        {
            await gate.WaitUntilReachedAsync();
            // The body is complete, so only what this file can still use stays reserved.
            Assert.Equal(2 * size, Guard(host).ReservedBytes);

            time.Fire();
        }
        finally
        {
            gate.Release();
        }

        Assert.Equal(HttpStatusCode.Accepted, (await upload).StatusCode);
        Assert.Equal(size, await _context.GetChargedBytesAsync(owner));
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // ------------------------------------------------------------------ real web server

    [Fact]
    public async Task Kestrel_LargeUpload_IsStoredByteIdentically()
    {
        using WebApplicationFactory<Program> host = CreateHost(concurrentUploads: 1);
        using HttpClient client = CreateKestrelClient(host);
        byte[] pdf = SizedPdf((int)FileIngestionService.MaximumFileSizeBytes);
        // Every position matters, so that a lost or repeated block is noticed.
        for (int index = 9; index < pdf.Length - 8; index++)
        {
            pdf[index] = (byte)(index * 31 >> 7);
        }

        HttpResponseMessage response =
            await _context.UploadAsync(client, await _context.CreateOwnerAsync(), pdf);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        string stored = Assert.Single(StoredFiles(factory.QuarantineRootPath));
        Assert.Equal(SHA256.HashData(pdf), SHA256.HashData(await File.ReadAllBytesAsync(stored)));
    }

    // Kestrel reads bodies of a known length and chunked bodies in different ways.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kestrel_ReceiveTimeout_AnswersAndStillAcceptsTheRestOfTheBody(bool knownLength)
    {
        var time = new ReceiveTimeoutControl();
        var bodyHandling = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using WebApplicationFactory<Program> host = CreateHost(
            concurrentUploads: 1,
            time,
            services => services
                .AddLogging(logging =>
                    logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Information))
                .AddSingleton<ILoggerProvider>(new CallbackLoggerProvider((_, message) =>
                {
                    // Kestrel logs one of these two when it starts to discard an unread body.
                    if (message.Contains("without reading the entire request body", StringComparison.Ordinal)
                        || message.Contains("draining of the request body failed", StringComparison.Ordinal))
                    {
                        bodyHandling.TrySetResult(message);
                    }
                })));
        using HttpClient client = CreateKestrelClient(host);
        MultipartBody body = MultipartBody.Create(SizedPdf(256 * 1024));
        GatedContent stalled = body.ToGatedContent(body.FileStart + (160 * 1024));
        stalled.Headers.ContentLength = knownLength ? body.Bytes.Length : null;
        Guid owner = await _context.CreateOwnerAsync();
        Task<HttpResponseMessage> upload =
            _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, stalled);
        try
        {
            await WaitUntilAsync(
                () => StoredFiles(factory.TempRootPath).Select(path => new FileInfo(path)).Any(file => file.Length > 0),
                "the upload is writing its temp file");

            time.Fire();

            Assert.Contains(
                "without reading the entire request body",
                await bodyHandling.Task.WaitAsync(TimeSpan.FromSeconds(20)),
                StringComparison.Ordinal);
            // HttpClient reads the response only after it has sent the whole body.
            stalled.Release();
            await AssertProblemAsync(
                await upload.WaitAsync(TimeSpan.FromSeconds(20)),
                HttpStatusCode.RequestTimeout,
                FileIngestionService.ReceiveTimeoutCode);
        }
        finally
        {
            stalled.Release();
        }

        Assert.Empty(ListNames(factory.TempRootPath));
    }

    // ------------------------------------------------------------------ client

    [Fact]
    public async Task ClientSdk_ReportsBothLimitsAsApiExceptions()
    {
        var time = new ReceiveTimeoutControl();
        using WebApplicationFactory<Program> host = CreateHost(concurrentUploads: 1, time);
        using HttpClient httpClient = _context.CreateClient(host);
        using var sdk = new FileSentryClient(httpClient, new FileSentryClientOptions
        {
            BaseAddress = httpClient.BaseAddress!,
            ApiKey = factory.ServiceApiKey
        });
        byte[] pdf = SizedPdf(4096);
        MultipartBody body = MultipartBody.Create(pdf);
        GatedContent stalled = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> held = SendAsServiceAsync(httpClient, stalled);
        try
        {
            await WaitUntilAsync(
                () => Guard(host).ReservedBytes == UploadReservation,
                "the first upload was admitted");
            FileSentryApiException limited = await Assert.ThrowsAsync<FileSentryApiException>(
                () => sdk.UploadAsync(new MemoryStream(pdf), "limited.pdf"));
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal("UPLOAD_CONCURRENCY_LIMITED", limited.Code);
        }
        finally
        {
            stalled.Release();
        }

        Assert.Equal(HttpStatusCode.Accepted, (await held).StatusCode);

        // The timeout fires while the SDK's stream is being read, after the request started.
        FileSentryApiException timedOut = await Assert.ThrowsAsync<FileSentryApiException>(
            () => sdk.UploadAsync(new FiringStream(pdf, async () =>
            {
                await WaitUntilAsync(
                    () => Guard(host).ReservedBytes == UploadReservation && time.IsArmed,
                    "the SDK upload was admitted");
                time.Fire();
            }), "slow.pdf"));
        Assert.Equal(HttpStatusCode.RequestTimeout, timedOut.StatusCode);
        Assert.Equal("UPLOAD_TIMEOUT", timedOut.Code);
    }

    // ------------------------------------------------------------------ helpers

    private WebApplicationFactory<Program> CreateHost(
        int concurrentUploads,
        ReceiveTimeoutControl? time = null,
        Action<IServiceCollection>? services = null,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UploadLimits:MaximumConcurrentPerOwner"] = concurrentUploads.ToString(),
                    ["UploadLimits:MaximumReceiveSeconds"] =
                        ReceiveTimeoutControl.Limit.TotalSeconds.ToString()
                }));
            builder.ConfigureTestServices(target =>
            {
                if (time is not null)
                {
                    target.AddSingleton<TimeProvider>(time);
                }

                services?.Invoke(target);
                target.ConfigureDbContext<FileSentryDbContext>(options =>
                    options.AddInterceptors(interceptors));
            });
        });

    private static HttpClient CreateKestrelClient(WebApplicationFactory<Program> host)
    {
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.StartServer();
        return new HttpClient { BaseAddress = host.ClientOptions.BaseAddress };
    }

    private static StorageCapacityGuard Guard(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<StorageCapacityGuard>();

    private async Task<HttpResponseMessage> SendAsServiceAsync(HttpClient client, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files") { Content = content };
        request.Headers.Add("X-Api-Key", factory.ServiceApiKey);
        return await client.SendAsync(request);
    }

    private async Task SetRecordSizeAsync(Guid owner, long sizeBytes)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .Where(record => record.OwnerId == owner)
            .ExecuteUpdateAsync(setters => setters.SetProperty(record => record.SizeBytes, sizeBytes));
    }

    // Cancels like a disconnected client, while the body is being read.
    private static async Task CancelUploadAsync(WebApplicationFactory<Program> host, Guid owner)
    {
        using var cancellation = new CancellationTokenSource();
        MultipartBody body = MultipartBody.Create(SizedPdf(4096));
        await using var aborted = new FiringStream(body.Bytes, cancellation.CancelAsync);
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider
            .GetRequiredService<FileIngestionService>()
            .IngestAsync(aborted, MultipartBody.ContentType, owner, "cancelled", cancellation.Token));
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }

    // Real time, except that the receive timeout elapses only when the test says so.
    private sealed class ReceiveTimeoutControl : TimeProvider
    {
        // Recognizable among the other timers of the host.
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(1234);

        private volatile ControlledTimer? _timer;

        public bool IsArmed => _timer is { IsDisposed: false };

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) =>
            dueTime == Limit
                ? _timer = new ControlledTimer(() => callback(state))
                : base.CreateTimer(callback, state, dueTime, period);

        public void Fire()
        {
            ControlledTimer timer = _timer
                ?? throw new InvalidOperationException("No receive timeout was started.");
            timer.Fire();
        }

        private sealed class ControlledTimer(Action callback) : ITimer
        {
            private volatile bool _disposed;

            public bool IsDisposed => _disposed;

            public void Fire()
            {
                if (!_disposed)
                {
                    callback();
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class SwitchableProbe : IStorageSpaceProbe
    {
        public long Available { get; set; }

        public StorageSpace Read(string directoryPath) => new("shared", Available);
    }

    // Serves half of its bytes, runs the callback, and then serves the rest.
    private sealed class FiringStream(byte[] bytes, Func<Task> callback) : MemoryStream(bytes)
    {
        private bool _fired;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int half = (int)Length / 2;
            if (Position < half)
            {
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, half)], cancellationToken);
            }

            if (!_fired)
            {
                _fired = true;
                await callback();
            }

            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
