using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class MetricExportTests(AuthenticationApiFactory factory)
{
    private const string CollectorSecret = "collector-secret-value";
    private const string FailureMessage = "Metrics could not be sent to the collector.";

    // Settings of the SDK that would change where or what the API exports.
    private static readonly Dictionary<string, string> OpenTelemetryVariables = new()
    {
        ["OTEL_SDK_DISABLED"] = "true",
        ["OTEL_SERVICE_NAME"] = "leaked-service-name",
        ["OTEL_RESOURCE_ATTRIBUTES"] = "host.name=leaked-host-name",
        ["OTEL_METRICS_EXEMPLAR_FILTER"] = "always_on",
        ["OTEL_DOTNET_EXPERIMENTAL_METRICS_EXEMPLAR_FILTER_HISTOGRAMS"] = "always_on",
        ["OTEL_METRIC_EXPORT_INTERVAL"] = "3600000",
        ["OTEL_EXPORTER_OTLP_HEADERS"] = "x-leaked-header=1",
        ["OTEL_EXPORTER_OTLP_METRICS_HEADERS"] = "x-leaked-header=1",
        ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc",
        ["OTEL_EXPORTER_OTLP_METRICS_PROTOCOL"] = "grpc",
        ["OTEL_EXPORTER_OTLP_COMPRESSION"] = "gzip",
        ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "1",
        ["OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE"] = "delta",
        // An unknown value stops the SDK if it reads the variable.
        ["OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY"] = "unknown",
        ["otel_dotnet_experimental_otlp_retry"] = "unknown",
        ["OTEL_LOG_LEVEL"] = "debug",
        ["OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS"] = "stdout"
    };

    [Fact]
    public async Task OnlyAllowedMetricsAreSent_WithoutForbiddenContent()
    {
        await using var receiver = new OtlpReceiver();
        await using var otherReceiver = new OtlpReceiver();
        var connectionString = new NpgsqlConnectionStringBuilder(DatabaseConnectionString)
        {
            PersistSecurityInfo = true
        };
        var environment = new Dictionary<string, string>(OpenTelemetryVariables)
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = otherReceiver.Endpoint,
            ["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = otherReceiver.Endpoint,
            ["ConnectionStrings__PostgreSql"] = connectionString.ToString(),
            ["Telemetry__Endpoint"] = receiver.Endpoint + "/base",
            ["Telemetry__Headers"] = $"Authorization=Bearer%20{CollectorSecret}"
        };
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, environment);
        await using ApiProcess _ = api;
        using HttpClient __ = client;

        string email = $"leaked-{Guid.NewGuid():N}@example.com";
        var credentials = new { email, password = "Leaked-Password-1!" };
        string correlationId = $"leaked-correlation-{Guid.NewGuid():N}";
        client.DefaultRequestHeaders.Add("X-Correlation-ID", correlationId);
        (await client.PostAsJsonAsync("/api/v1/auth/register", credentials)).EnsureSuccessStatusCode();
        JsonElement login = await ReadJsonAsync(await client.PostAsJsonAsync("/api/v1/auth/login", credentials));
        string token = login.GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        JsonElement user = await ReadJsonAsync(await client.GetAsync("/api/v1/auth/me"));
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(TestFileContent.Pdf()), "file", "leaked-file-name.pdf" }
        };
        JsonElement file = await ReadJsonAsync(await client.PostAsync("/api/v1/files", form));
        string fileId = file.GetProperty("fileId").GetString()!;
        await ReadJsonAsync(await client.GetAsync($"/api/v1/files/{fileId}"));
        await client.GetAsync($"/leaked-path/{fileId}?leaked-query=1");
        await client.SendAsync(new HttpRequestMessage(new HttpMethod("LEAKEDMETHOD"), "/health/live"));
        IEnumerable<string> threadNames = api.ThreadNames.ToArray();

        // Stopping sends the last values, long before the first interval of 60 seconds ends.
        (int exitCode, TimeSpan _) = await api.StopAsync();

        Assert.Equal(0, exitCode);
        Assert.Contains("OpenTelemetry-P", threadNames);
        Assert.Equal(0, otherReceiver.Connections);
        (string head, byte[] body) = Assert.Single(receiver.Requests);
        Assert.StartsWith("POST /base/v1/metrics HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains($"Authorization: Bearer {CollectorSecret}\r\n", head, StringComparison.Ordinal);
        Assert.DoesNotContain("x-leaked", head, StringComparison.OrdinalIgnoreCase);

        var metrics = new OtlpMetrics(body);
        Assert.Equal(
            ["service.name", "service.version", "telemetry.sdk.language", "telemetry.sdk.name", "telemetry.sdk.version"],
            metrics.Resource.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("filesentry-api", metrics.Resource["service.name"]);
        Assert.Empty(metrics.ScopeAttributes);
        Assert.DoesNotContain(metrics.Points, point => point.HasExemplar);

        // The table "Metrics of the platform" in docs/metrics.md, as a running API reports it. The two
        // counters for failed commands and connection timeouts have no value here. The own metrics have
        // their own tests.
        Assert.Equal(
            [
                "aspnetcore.rate_limiting.requests, Counter, {request}, aspnetcore.rate_limiting.policy+aspnetcore.rate_limiting.result",
                "db.client.connection.count, UpDownCounter, {connection}, db.client.connection.state",
                "db.client.connection.max, UpDownCounter, {connection}, ",
                "db.client.operation.duration, Histogram, s, ",
                "dotnet.gc.collections, Counter, {collection}, gc.heap.generation",
                "dotnet.process.cpu.time, Counter, s, cpu.mode",
                "dotnet.process.memory.working_set, UpDownCounter, By, ",
                "dotnet.thread_pool.queue.length, UpDownCounter, {work_item}, ",
                "http.server.active_requests, UpDownCounter, {request}, http.request.method",
                "http.server.request.duration, Histogram, s, http.request.method+http.response.status_code",
                "http.server.request.duration, Histogram, s, http.request.method+http.response.status_code+http.route",
                "kestrel.active_connections, UpDownCounter, {connection}, "
            ],
            metrics.Points
                .Where(point => !point.Name.StartsWith("filesentry.", StringComparison.Ordinal))
                .Select(point => $"{point.Name}, {point.Instrument}, {point.Unit}, "
                    + string.Join('+', point.Attributes.Keys.Order(StringComparer.Ordinal)))
                .Distinct()
                .Order(StringComparer.Ordinal));
        Assert.Equal(
            ["GET", "POST", "_OTHER"],
            Values("http.request.method"));
        Assert.Equal(
            [
                "api/v1/auth/login", "api/v1/auth/me", "api/v1/auth/register", "api/v1/files",
                "api/v1/files/{fileId:guid}", "/health/live"
            ],
            Values("http.route").Order(Comparer<string>.Create((a, b) =>
                string.CompareOrdinal(a.TrimStart('/'), b.TrimStart('/')))));

        string text = Encoding.UTF8.GetString(body);
        string[] forbidden =
        [
            "leaked", "LEAKED", "127.0.0.1", "localhost", Environment.MachineName, connectionString.Host!,
            connectionString.Username!, connectionString.Password!, connectionString.Database!, email, token,
            correlationId, fileId, user.GetProperty("userId").GetString()!, api.StorageRoot, CollectorSecret,
            "SELECT", "INSERT"
        ];
        Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(CollectorSecret, api.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenTelemetry", api.Output, StringComparison.OrdinalIgnoreCase);

        IEnumerable<string> Values(string attribute) => metrics.Points
            .Select(point => point.Attributes.GetValueOrDefault(attribute))
            .OfType<string>()
            .Distinct()
            .Order(StringComparer.Ordinal);
    }

    // In this process, because the API has no own metrics yet and a test has to add some.
    [Fact]
    public async Task UnlistedMetricsAndAttributesAreDropped()
    {
        await using var receiver = new OtlpReceiver();
        using (WebApplicationFactory<Program> api = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Telemetry:Endpoint", receiver.Endpoint)))
        {
            Meter ownMeter = api.Services.GetRequiredService<FileSentryMeter>().Meter;
            ownMeter.CreateCounter<long>("filesentry.unlisted").Add(1);
            using var libraryMeter = new Meter("Npgsql");
            libraryMeter.CreateCounter<long>("db.client.unlisted").Add(1);
            libraryMeter.CreateCounter<long>("db.client.operation.failed").Add(
                1, new KeyValuePair<string, object?>("unlisted.attribute", "unlisted value"));
            // Attributes of the meter would be sent with the allowed metric.
            using var taggedMeter = new Meter(
                "Npgsql", null, [new KeyValuePair<string, object?>("unlisted.meter.attribute", "unlisted value")]);
            taggedMeter.CreateCounter<long>("db.client.operation.failed").Add(1);
        }

        var metrics = new OtlpMetrics(Assert.Single(receiver.Requests).Body);
        // Npgsql counts its own failed commands with a unit, for example a query that the end of the host cancels.
        Assert.Empty(Assert.Single(
            metrics.Points,
            point => point is { Name: "db.client.operation.failed", Unit: "" }).Attributes);
        Assert.DoesNotContain(
            "unlisted", Encoding.UTF8.GetString(receiver.Requests[0].Body), StringComparison.Ordinal);
    }

    // The allow-list drops the pool name anyway. This is the second line of defense.
    [Fact]
    public async Task ConnectionPoolIsNotNamedAfterTheConnectionString()
    {
        await using var receiver = new OtlpReceiver();
        // Tells the pools of this host from those of other hosts of this test process.
        string applicationName = $"pool-{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(DatabaseConnectionString)
        {
            ApplicationName = applicationName
        };
        using WebApplicationFactory<Program> api = factory.WithWebHostBuilder(builder => builder
            .UseSetting("Telemetry:Endpoint", receiver.Endpoint)
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:PostgreSql"] = connectionString.ToString() })));
        using HttpClient client = api.CreateClient();
        (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();

        var poolNames = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument is { Meter.Name: "Npgsql", Name: "db.client.connection.max" })
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, _, tags, _) =>
        {
            foreach ((string key, object? value) in tags)
            {
                if (key == "db.client.connection.pool.name")
                {
                    poolNames.Add(value?.ToString());
                }
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();

        Assert.Contains("filesentry", poolNames);
        Assert.DoesNotContain(
            poolNames, name => name?.Contains(applicationName, StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(16, true)]
    public async Task GrpcCollectorReceivesMetrics(int status, bool logsFailure)
    {
        var received = new TaskCompletionSource<(string? Authorization, byte[] Body)>();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        await using WebApplication collector = builder.Build();
        collector.MapPost("/opentelemetry.proto.collector.metrics.v1.MetricsService/Export", async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            context.Response.ContentType = "application/grpc";
            context.Response.DeclareTrailer("grpc-status");
            await context.Response.Body.WriteAsync(new byte[5]);
            context.Response.AppendTrailer("grpc-status", status.ToString());
            // The message follows a prefix of 5 bytes.
            received.TrySetResult((context.Request.Headers.Authorization, body.ToArray()[5..]));
        });
        await collector.StartAsync();
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
        {
            ["Telemetry__Endpoint"] = collector.Urls.Single(),
            ["Telemetry__Protocol"] = "grpc",
            ["Telemetry__Headers"] = $"authorization=Bearer {CollectorSecret}"
        });
        await using ApiProcess _ = api;
        client.Dispose();

        await api.StopAsync();

        (string? authorization, byte[] message) = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal($"Bearer {CollectorSecret}", authorization);
        Assert.Contains(new OtlpMetrics(message).Points, point => point.Name == "dotnet.process.cpu.time");
        Assert.Equal(logsFailure, api.Output.Contains("(Reason=gRPC 16)", StringComparison.Ordinal));
        Assert.Equal(logsFailure, api.Output.Contains(FailureMessage, StringComparison.Ordinal));
    }

    // .NET reads the trusted authorities of this process from SSL_CERT_FILE, in addition to those of the system.
    [Theory]
    [InlineData("http/protobuf", true, "localhost")]
    [InlineData("http/protobuf", false, "localhost")]
    [InlineData("http/protobuf", true, "other.example")]
    [InlineData("grpc", true, "localhost")]
    [InlineData("grpc", false, "localhost")]
    [InlineData("grpc", true, "other.example")]
    public async Task OnlyCollectorWithValidCertificateReceivesMetrics(
        string protocol, bool trustsAuthority, string certificateName)
    {
        // Both authorities have the same name.
        using X509Certificate2 authority = CreateCertificateAuthority();
        using X509Certificate2 otherAuthority = CreateCertificateAuthority();
        using X509Certificate2 certificate = CreateServerCertificate(authority, certificateName);
        var requests = new ConcurrentQueue<(string? Authorization, byte[] Body)>();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using WebApplication collector = builder.Build();
        collector.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            requests.Enqueue((context.Request.Headers.Authorization, body.ToArray()));
            if (protocol == "grpc")
            {
                context.Response.ContentType = "application/grpc";
                context.Response.DeclareTrailer("grpc-status");
                await context.Response.Body.WriteAsync(new byte[5]);
                context.Response.AppendTrailer("grpc-status", "0");
            }
        });
        await collector.StartAsync();
        string trustFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(
                trustFile, (trustsAuthority ? authority : otherAuthority).ExportCertificatePem());
            (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
            {
                ["SSL_CERT_FILE"] = trustFile,
                ["Telemetry__Endpoint"] = $"https://localhost:{new Uri(collector.Urls.Single()).Port}",
                ["Telemetry__Protocol"] = protocol,
                ["Telemetry__IntervalSeconds"] = "1",
                ["Telemetry__Headers"] = $"Authorization=Bearer {CollectorSecret}"
            });
            await using ApiProcess _ = api;
            using HttpClient __ = client;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (requests.IsEmpty && !api.Output.Contains(FailureMessage, StringComparison.Ordinal))
            {
                await Task.Delay(50, timeout.Token);
            }

            (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();
            // Stopping sends the metrics once more.
            (int exitCode, TimeSpan _) = await api.StopAsync();

            Assert.Equal(0, exitCode);
            Assert.DoesNotContain(CollectorSecret, api.Output, StringComparison.Ordinal);
            if (trustsAuthority && certificateName == "localhost")
            {
                Assert.DoesNotContain(FailureMessage, api.Output, StringComparison.Ordinal);
                Assert.All(requests, request => Assert.Equal($"Bearer {CollectorSecret}", request.Authorization));
                // In gRPC, the message follows a prefix of 5 bytes.
                Assert.Contains(
                    new OtlpMetrics(requests.First().Body[(protocol == "grpc" ? 5 : 0)..]).Points,
                    point => point.Name == "dotnet.process.cpu.time");
            }
            else
            {
                Assert.Empty(requests);
                Assert.Contains("(Reason=SecureConnectionError)", api.Output, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(trustFile);
        }
    }

    [Fact]
    public async Task WithoutEndpoint_NothingIsStarted()
    {
        await using var receiver = new OtlpReceiver();
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
        {
            // Compose passes empty values.
            ["Telemetry__Endpoint"] = "",
            ["Telemetry__Protocol"] = "",
            ["Telemetry__Headers"] = "",
            ["Telemetry__IntervalSeconds"] = "",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = receiver.Endpoint,
            ["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = receiver.Endpoint,
            ["OTEL_METRICS_EXPORTER"] = "otlp",
            ["OTEL_METRIC_EXPORT_INTERVAL"] = "100"
        });
        await using ApiProcess _ = api;
        using (client)
        {
            (await client.GetAsync("/health/live")).EnsureSuccessStatusCode();
        }

        IEnumerable<string> threadNames = api.ThreadNames.ToArray();
        await api.StopAsync();

        Assert.DoesNotContain(threadNames, name => name.StartsWith("OpenTelemetry", StringComparison.Ordinal));
        Assert.DoesNotContain("Metrics", api.Output, StringComparison.Ordinal);
        Assert.Equal(0, receiver.Connections);
    }

    [Fact]
    public async Task Migration_ExportsNothingButChecksTheSettings()
    {
        await using var receiver = new OtlpReceiver();
        (int exitCode, string output) = await ApiProcess.RunMigrationAsync(factory, new Dictionary<string, string>
        {
            ["Telemetry__Endpoint"] = receiver.Endpoint,
            ["Telemetry__IntervalSeconds"] = "1"
        });
        Assert.True(exitCode == 0, output);
        Assert.Equal(0, receiver.Connections);

        (exitCode, output) = await ApiProcess.RunMigrationAsync(factory, new Dictionary<string, string>
        {
            ["Telemetry__Endpoint"] = "http://user:endpoint-password@collector:4318",
            ["Telemetry__Headers"] = $"Authorization=Bearer {CollectorSecret}"
        });
        Assert.NotEqual(0, exitCode);
        Assert.Contains("Telemetry:Endpoint must be an absolute http or https URL", output, StringComparison.Ordinal);
        Assert.DoesNotContain("endpoint-password", output, StringComparison.Ordinal);
        Assert.DoesNotContain(CollectorSecret, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refuses", "ConnectionError")]
    [InlineData("never answers", null)]
    [InlineData("fails", "HTTP 500")]
    [InlineData("fails without end", "HTTP 500")]
    [InlineData("succeeds without end", null)]
    [InlineData("sends endless headers", "ConfigurationLimitExceeded")]
    [InlineData("redirects", "HTTP 307")]
    public async Task BrokenCollector_DoesNotDisturbTheApi(string behavior, string? expectedReason)
    {
        await using var redirectTarget = new OtlpReceiver();
        await using var receiver = new OtlpReceiver((stream, cancellationToken) => behavior switch
        {
            "never answers" => Task.Delay(Timeout.Infinite, cancellationToken),
            "fails" => stream.WriteAsync(
                "HTTP/1.1 500 leaked reason\r\nContent-Length: 11\r\n\r\nleaked body"u8.ToArray(),
                cancellationToken).AsTask(),
            "fails without end" => WriteEndlesslyAsync(stream, "HTTP/1.1 500 Error\r\n\r\n", cancellationToken),
            "succeeds without end" => WriteEndlesslyAsync(stream, "HTTP/1.1 200 OK\r\n\r\n", cancellationToken),
            "sends endless headers" => WriteEndlesslyAsync(stream, "HTTP/1.1 200 OK\r\nA: ", cancellationToken),
            _ => stream.WriteAsync(
                Encoding.ASCII.GetBytes($"HTTP/1.1 307 Redirect\r\nLocation: {redirectTarget.Endpoint}/v1/metrics\r\n"
                    + "Content-Length: 0\r\n\r\n"),
                cancellationToken).AsTask()
        });
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
        {
            ["Telemetry__Endpoint"] = behavior == "refuses" ? UnusedEndpoint() : receiver.Endpoint,
            ["Telemetry__IntervalSeconds"] = "1",
            ["Telemetry__Headers"] = $"Authorization=Bearer {CollectorSecret}"
        });
        await using ApiProcess _ = api;
        using HttpClient __ = client;

        // At least three exports, or one that is still running.
        long start = Stopwatch.GetTimestamp();
        TimeSpan slowest = TimeSpan.Zero;
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(4))
        {
            long requestStart = Stopwatch.GetTimestamp();
            (await client.GetAsync("/health/ready")).EnsureSuccessStatusCode();
            slowest = TimeSpan.FromTicks(Math.Max(slowest.Ticks, Stopwatch.GetElapsedTime(requestStart).Ticks));
            await Task.Delay(50);
        }

        long workingSet = api.WorkingSetBytes;
        (int exitCode, TimeSpan stopDuration) = await api.StopAsync();

        // Far below the export timeout of 10 seconds. The API itself needs much less.
        Assert.InRange(slowest, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        Assert.InRange(stopDuration, TimeSpan.Zero, TimeSpan.FromSeconds(6));
        Assert.Equal(0, exitCode);
        Assert.InRange(workingSet, 0, 400L * 1024 * 1024);
        if (behavior != "refuses")
        {
            Assert.InRange(receiver.Requests.Count, behavior == "never answers" ? 1 : 3, int.MaxValue);
        }

        string[] failures = [.. api.Output.Split('\n').Where(line => line.Contains(FailureMessage, StringComparison.Ordinal))];
        if (expectedReason is not null)
        {
            Assert.EndsWith($"(Reason={expectedReason})", Assert.Single(failures), StringComparison.Ordinal);
        }

        Assert.InRange(failures.Length, 0, 1);
        Assert.DoesNotContain("leaked", api.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(CollectorSecret, api.Output, StringComparison.Ordinal);
        Assert.Equal(0, redirectTarget.Connections);
    }

    private string DatabaseConnectionString =>
        factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("PostgreSql")!;

    private static X509Certificate2 CreateCertificateAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Test authority", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 authority, string hostName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Test collector", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(hostName);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.Create(
            authority, authority.NotBefore, authority.NotAfter, RandomNumberGenerator.GetBytes(8));
        return certificate.CopyWithPrivateKey(key);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task WriteEndlesslyAsync(
        NetworkStream stream, string head, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
        byte[] block = new byte[64 * 1024];
        Array.Fill(block, (byte)'a');
        while (true)
        {
            await stream.WriteAsync(block, cancellationToken);
        }
    }

    private static string UnusedEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }
}
