using System.Data.Common;
using System.Diagnostics.Metrics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Win32.SafeHandles;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The section "Uploads and storage space" of docs/metrics.md.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class UploadMetricsTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int Size = 4096;
    private const int FileLimit = (int)FileIngestionService.MaximumFileSizeBytes;

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly OtlpReceiver _receiver = new();

    public Task InitializeAsync() => _context.ResetAsync();

    public async Task DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _context.ResetAsync();
    }

    // ------------------------------------------------------------------ outcomes

    [Fact]
    public async Task EachRejectedBody_CountsOnce_WithTheCodeOfItsResponse()
    {
        (string Outcome, HttpContent Content)[] uploads =
        [
            ("invalid_multipart", new StringContent("{}", Encoding.UTF8, "application/json")),
            ("invalid_multipart", Multipart("--other\r\n\r\nunfinished")),
            ("file_required", new MultipartFormDataContent { { new StringContent("value"), "note" } }),
            ("multiple_files", Files(("a.pdf", SizedPdf(Size)), ("b.pdf", SizedPdf(Size)))),
            ("empty_file", Files(("a.pdf", []))),
            ("file_too_large", Files(("a.pdf", SizedPdf(FileLimit + 1)))),
            ("unsupported_extension", Files(("a.leaked", SizedPdf(Size)))),
            ("invalid_docx", Files(("a.docx", TestFileContent.GenericZip()))),
            ("invalid_file_signature", Files(("a.pdf", new byte[Size]))),
            ("file_type_mismatch", Files(("a.png", SizedPdf(Size)))),
            ("accepted", Files(("a.pdf", SizedPdf(Size))))
        ];
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();

        foreach ((string outcome, HttpContent content) in uploads)
        {
            using HttpResponseMessage response = await SendAsync(client, owner, content);
            Assert.Equal(outcome, await ReadOutcomeAsync(response));
        }

        // None of these is an upload that passed authentication.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsync("/api/v1/files", Files(("a.pdf", SizedPdf(Size))))).StatusCode);
        (await _context.SendAsync(client, HttpMethod.Get, "/api/v1/files", owner)).EnsureSuccessStatusCode();
        await _context.SendAsync(client, HttpMethod.Put, "/api/v1/files", owner);

        await metrics.AssertOutcomesAsync([.. uploads.Select(upload => upload.Outcome)]);
        // Rejected uploads have no duration, no size, and no steps.
        Assert.Equal([Size], metrics.Sizes);
        Assert.Single(metrics.Durations);
        Assert.Equal(["commit", "receive", "store", "validate"], metrics.Steps.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("upload_rate_limited", "UploadRateLimit:PermitLimit", "1")]
    [InlineData("storage_quota_exceeded", "StorageQuota:DefaultOwnerQuotaBytes", "10485760")]
    [InlineData("scan_backlog_full", "ScanBacklog:MaximumWaitingFiles", "1")]
    public async Task UploadRejectedBeforeItsBody_CountsOnce(string outcome, string setting, string value)
    {
        using WebApplicationFactory<Program> host = CreateHost(new() { [setting] = value });
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();

        // The first upload uses the whole quota.
        Assert.Equal("accepted", await UploadAsync(client, owner, FileLimit));
        Assert.Equal(outcome, await UploadAsync(client, owner));

        await metrics.AssertOutcomesAsync("accepted", outcome);
    }

    [Fact]
    public async Task UploadWithoutSpace_CountsOnce_AndTheSpaceIsReported()
    {
        var probe = new AreaProbe { ["temp"] = 100, ["quarantine"] = 200, ["clean"] = null };
        using WebApplicationFactory<Program> host = CreateHost(
            services: services => services.AddSingleton<IStorageSpaceProbe>(probe));
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);

        Assert.Equal("storage_capacity_exceeded", await UploadAsync(client, await _context.CreateOwnerAsync()));

        await metrics.AssertOutcomesAsync("storage_capacity_exceeded");
        await WaitUntilAsync(() => metrics.ReadGauges().ContainsKey("readable clean"), "the space was measured");
        Assert.Equal(
            new Dictionary<string, long>
            {
                ["free temp"] = 100,
                ["free quarantine"] = 200,
                ["readable temp"] = 1,
                ["readable quarantine"] = 1,
                ["readable clean"] = 0,
                ["reserved temp"] = 0,
                ["reserved quarantine"] = 0,
                ["reserved clean"] = 0,
                ["free.minimum"] = StorageCapacityOptions.DefaultMinimumFreeBytes
            },
            metrics.ReadGauges());
    }

    [Fact]
    public async Task RunningUpload_IsActiveAndReserved_AndOneTooManyCountsOnce()
    {
        using WebApplicationFactory<Program> host =
            CreateHost(new() { ["UploadLimits:MaximumConcurrentPerOwner"] = "1" });
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();
        MultipartBody body = MultipartBody.Create(SizedPdf(Size));
        GatedContent held = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> upload = SendAsync(client, owner, held);
        try
        {
            await WaitUntilAsync(() => Guard(host).ReservedBytes > 0, "the upload was admitted");
            Assert.Equal(1, metrics.Active);
            Dictionary<string, long> gauges = metrics.ReadGauges();
            Assert.Equal(FileLimit, gauges["reserved temp"]);
            Assert.Equal(FileLimit, gauges["reserved quarantine"]);
            Assert.Equal(0, gauges["reserved clean"]);

            Assert.Equal("upload_concurrency_limited", await UploadAsync(client, owner));
            await metrics.AssertOutcomesAsync(expectedActive: 1, "upload_concurrency_limited");
        }
        finally
        {
            held.Release();
        }

        Assert.Equal("accepted", await ReadOutcomeAsync(await upload));
        await metrics.AssertOutcomesAsync("upload_concurrency_limited", "accepted");
        Assert.Equal(0, metrics.ReadGauges()["reserved temp"] + metrics.ReadGauges()["reserved quarantine"]);
    }

    [Fact]
    public async Task UploadThatIsTooSlow_CountsOnce()
    {
        using WebApplicationFactory<Program> host = CreateHost(
            new() { ["UploadLimits:MaximumReceiveSeconds"] = ShortReceiveTimeout.Limit.TotalSeconds.ToString() },
            services => services.AddSingleton<TimeProvider>(new ShortReceiveTimeout()));
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        MultipartBody body = MultipartBody.Create(SizedPdf(Size));
        GatedContent stalled = body.ToGatedContent(body.FileStart + 1);
        try
        {
            using HttpResponseMessage response =
                await SendAsync(client, await _context.CreateOwnerAsync(), stalled);
            Assert.Equal("upload_timeout", await ReadOutcomeAsync(response));
        }
        finally
        {
            stalled.Release();
        }

        await metrics.AssertOutcomesAsync("upload_timeout");
    }

    [Theory]
    [InlineData(CommitFault.LostAcknowledgement, false, "accepted")]
    [InlineData(CommitFault.RollBackThenFail, false, "upload_failed")]
    [InlineData(CommitFault.LostAcknowledgement, true, "commit_unknown")]
    public async Task FailedCommit_CountsOnce_WithWhatIsKnown(CommitFault fault, bool lockIsHeld, string outcome)
    {
        await using DatabaseSession holder = await _context.OpenSessionAsync();
        var interceptor = new CommitFaultInterceptor(fault, async fileId =>
        {
            if (lockIsHeld)
            {
                // The outcome cannot be found out while another session holds the lock of the file.
                await holder.ExecuteAsync("SELECT pg_advisory_lock(@key)",
                    ("key", StorageLockKeys.GetFileKey(fileId)));
            }
        });
        using WebApplicationFactory<Program> host = CreateHost(interceptors: interceptor);
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);

        // The client does not learn that the outcome is unknown.
        Assert.Equal(
            outcome == "commit_unknown" ? "upload_failed" : outcome,
            await UploadAsync(client, await _context.CreateOwnerAsync()));

        await metrics.AssertOutcomesAsync(outcome);
    }

    // A valid token whose subject is not an ID never reaches the upload itself.
    [Fact]
    public async Task ResponseWithoutAnErrorCode_CountsAsOther()
    {
        using WebApplicationFactory<Program> host = CreateHost();
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files")
        {
            Content = Files(("a.pdf", SizedPdf(Size)))
        };
        var token = new JwtSecurityToken(
            factory.Issuer,
            factory.Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, "leaked-subject")],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(factory.SigningKey)),
                SecurityAlgorithms.HmacSha256));
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);

        await metrics.AssertOutcomesAsync("other");
    }

    [Fact]
    public async Task ClientThatLeavesDuringTheTransaction_CountsAsCanceled()
    {
        var pause = new CommandPauseInterceptor(command =>
            command.CommandText.Contains("INSERT INTO \"FileRecords\"", StringComparison.Ordinal));
        using WebApplicationFactory<Program> host = CreateHost(interceptors: pause);
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        using var leave = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files")
        {
            Content = Files(("a.pdf", SizedPdf(Size)))
        };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _context.CreateToken(await _context.CreateOwnerAsync()));
        Task<HttpResponseMessage> upload = client.SendAsync(request, leave.Token);
        try
        {
            await pause.Gate.WaitUntilReachedAsync();
            await leave.CancelAsync();
        }
        finally
        {
            pause.Gate.Release();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);

        await metrics.AssertOutcomesAsync("canceled");
        Assert.Equal(0, Guard(host).ReservedBytes);
    }

    // With a real web server, because it decides which error a lost connection causes. A client that sends
    // invalid data is still there and gets a response.
    [Theory]
    [InlineData("closes", "canceled")]
    [InlineData("resets", "canceled")]
    [InlineData("closes after a chunk", "canceled")]
    [InlineData("sends an invalid chunk", "invalid_multipart")]
    public async Task ClientThatLeavesDuringTheBody_CountsAsCanceled(string behavior, string outcome)
    {
        using WebApplicationFactory<Program> host = CreateHost();
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.StartServer();
        using var metrics = new Recorder(host);
        MultipartBody body = MultipartBody.Create(SizedPdf(Size));
        bool chunked = behavior.Contains("chunk", StringComparison.Ordinal);
        string head = "POST /api/v1/files HTTP/1.1\r\nHost: localhost\r\n"
            + $"Authorization: Bearer {_context.CreateToken(await _context.CreateOwnerAsync())}\r\n"
            + $"Content-Type: {MultipartBody.ContentType}\r\n"
            + (chunked ? "Transfer-Encoding: chunked\r\n\r\n400\r\n" : $"Content-Length: {body.Bytes.Length}\r\n\r\n");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, host.ClientOptions.BaseAddress.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body.Bytes.AsMemory(0, 1024));
        await stream.WriteAsync(chunked ? "\r\n"u8.ToArray() : []);
        await WaitUntilAsync(
            () => new DirectoryInfo(factory.TempRootPath).EnumerateFiles().Any(),
            "the upload is writing its temp file");

        if (behavior == "sends an invalid chunk")
        {
            await stream.WriteAsync("invalid\r\n"u8.ToArray());
            using var reader = new StreamReader(stream);
            Assert.Contains("400", await reader.ReadLineAsync(), StringComparison.Ordinal);
        }
        else
        {
            if (behavior == "resets")
            {
                client.LingerState = new LingerOption(true, 0);
            }

            client.Close();
        }

        await metrics.AssertOutcomesAsync(outcome);
        Assert.Equal(0, Guard(host).ReservedBytes);
        Assert.Empty(ListNames(factory.TempRootPath));
    }

    // ------------------------------------------------------------------ steps

    // The flushes of the bytes and of the directory take 0.3 and 0.6 seconds. One of them, or both,
    // happen inside the transaction, whose commit takes 0.2 seconds.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachStep_HasItsOwnTime_AlsoWhenTheFlushIsInTheTransaction(bool unnamedFiles)
    {
        using WebApplicationFactory<Program> host = CreateHost(
            services: services => services.AddSingleton<StorageDisk>(new SlowDisk(unnamedFiles)),
            interceptors: new SlowCommit());
        using var metrics = new Recorder(host);
        using HttpClient client = _context.CreateClient(host);
        MultipartBody body = MultipartBody.Create(SizedPdf(Size));
        GatedContent slow = body.ToGatedContent(body.FileStart + 1);
        Task<HttpResponseMessage> upload = SendAsync(client, await _context.CreateOwnerAsync(), slow);
        await WaitUntilAsync(() => ListNames(factory.TempRootPath).Count == 1, "the body is being received");
        await Task.Delay(TimeSpan.FromSeconds(0.5));
        slow.Release();

        Assert.Equal("accepted", await ReadOutcomeAsync(await upload));

        await metrics.AssertOutcomesAsync("accepted");
        Dictionary<string, double> steps = metrics.Steps;
        Assert.InRange(steps["receive"], 0.45, 5);
        Assert.InRange(steps["validate"], 0, 0.4);
        Assert.InRange(steps["store"], 0.9, 5);
        // With the flush of the directory it would be more.
        Assert.InRange(steps["commit"], 0.2, 0.79);
        double duration = Assert.Single(metrics.Durations);
        Assert.InRange(steps.Values.Sum(), 1.55, duration);
        Assert.Equal([Size], metrics.Sizes);
    }

    // ------------------------------------------------------------------ export

    [Fact]
    public async Task ExportHasTheDocumentedMetrics_AndNothingAboutTheUpload()
    {
        Guid owner = await _context.CreateOwnerAsync();
        string token = _context.CreateToken(owner);
        var responses = new List<string>();
        using (WebApplicationFactory<Program> host = CreateHost())
        {
            using HttpClient client = _context.CreateClient(host);
            client.DefaultRequestHeaders.Add("X-Correlation-ID", "leaked-correlation-id");
            foreach ((string name, byte[] content) in new[]
            {
                ("leaked-name.pdf", SizedPdf(Size)),
                ("leaked-name.leaked", SizedPdf(Size))
            })
            {
                using HttpResponseMessage response = await SendAsync(client, owner, Files((name, content)));
                responses.Add(await response.Content.ReadAsStringAsync());
            }

            using var metrics = new Recorder(host);
            await WaitUntilAsync(() => metrics.ReadGauges().ContainsKey("free clean"), "the space was measured");
        }

        byte[] body = _receiver.Requests[^1].Body;
        // SampledMetricsTests covers the used storage, which comes from the database.
        List<OtlpMetrics.Point> points = [.. new OtlpMetrics(body).Points.Where(point =>
            point.Name.StartsWith("filesentry.upload", StringComparison.Ordinal)
            || (point.Name.StartsWith("filesentry.storage.", StringComparison.Ordinal)
                && point.Name != "filesentry.storage.used"))];
        Assert.Equal(
            [
                "filesentry.storage.free, Gauge, By, filesentry.storage.area=clean",
                "filesentry.storage.free, Gauge, By, filesentry.storage.area=quarantine",
                "filesentry.storage.free, Gauge, By, filesentry.storage.area=temp",
                "filesentry.storage.free.minimum, Gauge, By, ",
                "filesentry.storage.readable, Gauge, {state}, filesentry.storage.area=clean",
                "filesentry.storage.readable, Gauge, {state}, filesentry.storage.area=quarantine",
                "filesentry.storage.readable, Gauge, {state}, filesentry.storage.area=temp",
                "filesentry.storage.reserved, Gauge, By, filesentry.storage.area=clean",
                "filesentry.storage.reserved, Gauge, By, filesentry.storage.area=quarantine",
                "filesentry.storage.reserved, Gauge, By, filesentry.storage.area=temp",
                "filesentry.upload.active, UpDownCounter, {upload}, ",
                "filesentry.upload.duration, Histogram, s, ",
                "filesentry.upload.size, Histogram, By, ",
                "filesentry.upload.step.duration, Histogram, s, filesentry.upload.step=commit",
                "filesentry.upload.step.duration, Histogram, s, filesentry.upload.step=receive",
                "filesentry.upload.step.duration, Histogram, s, filesentry.upload.step=store",
                "filesentry.upload.step.duration, Histogram, s, filesentry.upload.step=validate",
                "filesentry.uploads, Counter, {upload}, filesentry.upload.outcome=accepted",
                "filesentry.uploads, Counter, {upload}, filesentry.upload.outcome=unsupported_extension"
            ],
            points.Select(point => $"{point.Name}, {point.Instrument}, {point.Unit}, "
                    + string.Join('+', point.Attributes.Select(attribute => $"{attribute.Key}={attribute.Value}")))
                .Order(StringComparer.Ordinal));
        Assert.All(
            points.Where(point => point.Name == "filesentry.uploads" || point.Instrument == "Histogram"),
            point => Assert.Equal(1, point.Value));
        Assert.Equal(0, points.Single(point => point.Name == "filesentry.upload.active").Value);

        string fileId = JsonDocument.Parse(responses[0]).RootElement.GetProperty("fileId").GetString()!;
        string text = Encoding.UTF8.GetString(body);
        string[] forbidden =
        [
            "leaked", owner.ToString(), owner.ToString("N"), fileId, fileId.Replace("-", ""), token,
            factory.StorageRootPath, "application/pdf"
        ];
        Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WithoutAnEndpoint_NothingIsMeasured()
    {
        using IServiceScope scope = factory.Services.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<UploadMeasurement>());
        Assert.Null(scope.ServiceProvider.GetService<UploadMetrics>());
        Assert.Null(scope.ServiceProvider.GetService<StorageSpaceSampler>());
    }

    // ------------------------------------------------------------------ helpers

    private WebApplicationFactory<Program> CreateHost(
        Dictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? services = null,
        params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Telemetry:Endpoint", _receiver.Endpoint);
            builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(configuration ?? []));
            builder.ConfigureTestServices(target =>
            {
                services?.Invoke(target);
                target.ConfigureDbContext<FileSentryDbContext>(options => options.AddInterceptors(interceptors));
            });
        });

    private static StorageCapacityGuard Guard(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<StorageCapacityGuard>();

    private Task<HttpResponseMessage> SendAsync(HttpClient client, Guid owner, HttpContent content) =>
        _context.SendAsync(client, HttpMethod.Post, "/api/v1/files", owner, content);

    private async Task<string> UploadAsync(HttpClient client, Guid owner, int size = Size)
    {
        using HttpResponseMessage response = await _context.UploadAsync(client, owner, SizedPdf(size));
        return await ReadOutcomeAsync(response);
    }

    private static async Task<string> ReadOutcomeAsync(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Accepted
            ? "accepted"
            : (await ReadProblemCodeAsync(response)).ToLowerInvariant();

    private static ByteArrayContent Multipart(string body)
    {
        var content = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MultipartBody.ContentType);
        return content;
    }

    private static MultipartFormDataContent Files(params (string Name, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach ((string name, byte[] content) in files)
        {
            form.Add(new ByteArrayContent(content), "file", name);
        }

        return form;
    }

    // Free space by the name of the area. An area without a value cannot be read.
    private sealed class AreaProbe : Dictionary<string, long?>, IStorageSpaceProbe
    {
        public StorageSpace Read(string directoryPath) =>
            new("shared", this[Path.GetFileName(directoryPath)] ?? throw new IOException("leaked"));
    }

    // Real time, except that the receive timeout ends early.
    private sealed class ShortReceiveTimeout : TimeProvider
    {
        // Recognizable among the other timers of the host.
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(1234);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == Limit ? TimeSpan.FromSeconds(0.2) : dueTime, period);
    }

    private sealed class SlowDisk(bool unnamedFiles) : StorageDisk
    {
        public override SafeFileHandle? TryCreateUnnamedFile(string directory) =>
            unnamedFiles ? base.TryCreateUnnamedFile(directory) : null;

        public override void Flush(SafeFileHandle handle)
        {
            base.Flush(handle);
            Thread.Sleep(Directory.Exists($"/proc/self/fd/{handle.DangerousGetHandle()}") ? 600 : 300);
        }
    }

    private sealed class SlowCommit : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(200, CancellationToken.None);
            return result;
        }
    }

    // Reads the metrics of one host. Listeners see the meters of all hosts in this process.
    private sealed class Recorder : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly MeterListener _listener = new();
        private readonly List<string> _outcomes = [];
        private readonly Dictionary<string, double> _steps = [];
        private readonly Dictionary<string, long> _gauges = [];
        private readonly List<double> _durations = [];
        private readonly List<long> _sizes = [];
        private long _active;

        public Recorder(WebApplicationFactory<Program> host)
        {
            Meter meter = host.Services.GetRequiredService<FileSentryMeter>().Meter;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public long Active => Read(() => _active);

        public List<double> Durations => Read(() => _durations.ToList());

        public List<long> Sizes => Read(() => _sizes.ToList());

        public Dictionary<string, double> Steps => Read(() => new Dictionary<string, double>(_steps));

        public Task AssertOutcomesAsync(params string[] expected) => AssertOutcomesAsync(0, expected);

        // A client can have its response before the request has ended.
        public async Task AssertOutcomesAsync(long expectedActive, params string[] expected)
        {
            await WaitUntilAsync(
                () => Read(() => _outcomes.Count >= expected.Length && _active == expectedActive),
                "every upload ended",
                () => Read(() => string.Join(' ', _outcomes)));
            Assert.Equal(expected, Read(() => _outcomes.ToArray()));
        }

        public Dictionary<string, long> ReadGauges()
        {
            lock (_lock)
            {
                _gauges.Clear();
                _listener.RecordObservableInstruments();
                return new Dictionary<string, long>(_gauges);
            }
        }

        public void Dispose() => _listener.Dispose();

        private T Read<T>(Func<T> read)
        {
            lock (_lock)
            {
                return read();
            }
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string tag = tags.IsEmpty ? string.Empty : (string)tags[0].Value!;
            Assert.InRange(tags.Length, 0, 1);
            lock (_lock)
            {
                switch (instrument.Name)
                {
                    case "filesentry.uploads":
                        Assert.Equal(1, value);
                        _outcomes.Add(tag);
                        break;
                    case "filesentry.upload.active":
                        _active += (long)value;
                        break;
                    case "filesentry.upload.duration":
                        _durations.Add(value);
                        break;
                    case "filesentry.upload.size":
                        _sizes.Add((long)value);
                        break;
                    case "filesentry.upload.step.duration":
                        _steps[tag] = value;
                        break;
                    default:
                        if (instrument.Name.StartsWith("filesentry.storage.", StringComparison.Ordinal)
                            && instrument.Name != "filesentry.storage.used")
                        {
                            _gauges.Add($"{instrument.Name["filesentry.storage.".Length..]} {tag}".Trim(), (long)value);
                        }

                        break;
                }
            }
        }
    }
}
