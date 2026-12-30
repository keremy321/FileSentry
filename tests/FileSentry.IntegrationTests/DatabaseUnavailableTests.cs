using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// The API runs, and its database stops answering. scripts/test-stack-failures.sh does the same with a real one.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class DatabaseUnavailableTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const string WrongKey = "wrong-service-key-with-a-sufficient-length";

    private readonly StorageMaintenanceTestContext _context = new(factory);
    private readonly ManualTime _time = new();

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Theory]
    // Nothing listens on this port, and this name does not exist.
    [InlineData("127.0.0.1", 1)]
    [InlineData("leaked-host.invalid", 5432)]
    public async Task ServiceKey_GetsTheSameAnswer_WhetherItIsRightOrWrong(string databaseHost, int port)
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        FileRecord file = await InsertCleanAsync(factory.ServiceId);
        using HttpClient client = _context.CreateClient(host);
        string before = await _context.SnapshotAsync();
        int logged = factory.LogMessages.Count;
        string[][] keys = [[factory.ServiceApiKey], [WrongKey], [factory.ServiceApiKey, WrongKey], [new string('k', 600)]];

        string working = StopDatabase(host, databaseHost, port);
        foreach ((HttpMethod method, string path) in FileRoutes(file.Id))
        {
            var answers = new List<string>();
            foreach (string[] key in keys)
            {
                using HttpResponseMessage response = await SendAsync(client, method, path, key);
                answers.Add(await AssertUnavailableAsync(response, path));
            }

            Assert.Single(answers.Distinct());
        }

        Assert.Equal(before, await _context.SnapshotAsync());
        string[] messages = factory.LogMessages.Skip(logged).ToArray();
        Assert.DoesNotContain(messages, message => message.Contains(factory.ServiceApiKey, StringComparison.Ordinal)
            || message.Contains(WrongKey, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.StartsWith("A request was rejected", StringComparison.Ordinal)
            && message.Contains(databaseHost, StringComparison.Ordinal));
        // The log does not show which requests had the right key.
        Assert.Single(messages
            .Where(message => message.Contains("was not authenticated. Failure message:", StringComparison.Ordinal))
            .Distinct());

        ConnectTo(host, working);
        _time.Elapsed += SharedDatabaseCheck.ResultLifetime;
        using HttpResponseMessage right = await SendAsync(client, HttpMethod.Get, "/api/v1/files", factory.ServiceApiKey);
        using HttpResponseMessage wrong = await SendAsync(client, HttpMethod.Get, "/api/v1/files", WrongKey);
        using HttpResponseMessage two = await SendAsync(
            client, HttpMethod.Get, "/api/v1/files", factory.ServiceApiKey, WrongKey);
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
        Assert.Contains(file.Id.ToString(), await right.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, two.StatusCode);
    }

    // Only the check of the key fails. Every later query would work.
    [Fact]
    public async Task KeyThatCannotBeChecked_LetsNothingThrough()
    {
        var failure = new FailingKeyCheck(() => throw new NpgsqlException("leaked", new IOException()));
        await using WebApplicationFactory<Program> host = CreateHost(failure);
        FileRecord file = await InsertCleanAsync(factory.ServiceId);
        using HttpClient client = _context.CreateClient(host);
        string before = await _context.SnapshotAsync();

        foreach ((HttpMethod method, string path) in FileRoutes(file.Id))
        {
            using HttpResponseMessage response = await SendAsync(client, method, path, factory.ServiceApiKey);
            await AssertUnavailableAsync(response, path);
        }

        Assert.Equal(6, failure.Runs);
        Assert.Equal(before, await _context.SnapshotAsync());
    }

    [Fact]
    public async Task UserRequests_GetTheSameAnswer_ExceptForUploads()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        Guid owner = await _context.CreateOwnerAsync();
        FileRecord file = await InsertCleanAsync(owner);
        using HttpClient client = _context.CreateClient(host);
        string before = await _context.SnapshotAsync();

        StopDatabase(host);
        foreach ((HttpMethod method, string path) in FileRoutes(file.Id).Where(route => route.Method != HttpMethod.Post))
        {
            using HttpResponseMessage response = await _context.SendAsync(client, method, path, owner);
            await AssertUnavailableAsync(response, path);
        }

        var credentials = new { email = "user@example.test", password = "Unavailable!Test9" };
        foreach (string path in new[] { "/api/v1/auth/login", "/api/v1/auth/register" })
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync(path, credentials);
            await AssertUnavailableAsync(response, path);
        }

        using HttpResponseMessage upload = await _context.UploadAsync(client, owner, TestFileContent.Pdf());
        Assert.Equal(HttpStatusCode.InternalServerError, upload.StatusCode);
        Assert.Equal("UPLOAD_FAILED", await ReadProblemCodeAsync(upload));
        Assert.Equal(before, await _context.SnapshotAsync());
    }

    [Fact]
    public async Task RequestsThatDoNotNeedTheKey_AnswerAsWithoutIt()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = _context.CreateClient(host);
        StopDatabase(host);

        using HttpResponseMessage live = await SendAsync(client, HttpMethod.Get, "/health/live", factory.ServiceApiKey);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using HttpResponseMessage ready = await SendAsync(client, HttpMethod.Get, "/health/ready", factory.ServiceApiKey);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync());
        // This route takes no service key.
        using HttpResponseMessage user = await SendAsync(client, HttpMethod.Get, "/api/v1/auth/me", factory.ServiceApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, user.StatusCode);
        using HttpResponseMessage without = await client.GetAsync("/api/v1/files");
        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        // Only the token counts, so a wrong one is certain.
        using var both = new HttpRequestMessage(HttpMethod.Get, "/api/v1/files");
        both.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        both.Headers.Add(ServiceAuthenticationDefaults.HeaderName, factory.ServiceApiKey);
        using HttpResponseMessage wrongToken = await client.SendAsync(both);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
    }

    [Fact]
    public async Task ErrorInTheQuery_StaysUnexpected()
    {
        var failure = new FailingKeyCheck(() => throw new PostgresException("leaked", "ERROR", "ERROR", "42703"));
        await using WebApplicationFactory<Program> host = CreateHost(failure);
        using HttpClient client = _context.CreateClient(host);

        await Assert.ThrowsAsync<PostgresException>(
            () => SendAsync(client, HttpMethod.Get, "/api/v1/files", factory.ServiceApiKey));
        // It is certain that this one is wrong.
        using HttpResponseMessage wrong = await SendAsync(client, HttpMethod.Get, "/api/v1/files", WrongKey);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(2, failure.Runs);
    }

    // They are checked before any rate limit, so the work that they cause must have a limit of its own.
    [Fact]
    public async Task WrongKeys_ShareOneQueryInEachPeriod()
    {
        var work = new DatabaseWork();
        await using WebApplicationFactory<Program> host = CreateHost(work);
        using HttpClient client = _context.CreateClient(host);

        for (int period = 1; period <= 5; period++)
        {
            HttpResponseMessage[] responses = await SendManyAsync(client, 100);
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
            Assert.Equal((period, period), (work.Commands, work.Connections));
            _time.Elapsed += SharedDatabaseCheck.ResultLifetime;
        }

        // Only a request that needs the key asks at all.
        using HttpResponseMessage live = await SendAsync(client, HttpMethod.Get, "/health/live", WrongKey);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(5, work.Commands);
    }

    // The same with the real time and the registration of the API.
    [Fact]
    public async Task FloodOfWrongKeys_CausesAtMostOneQueryEachSecond()
    {
        var work = new DatabaseWork();
        await using WebApplicationFactory<Program> host = _context.WithInterceptors(work);
        using HttpClient client = _context.CreateClient(host);
        int requests = 0;

        long start = TimeProvider.System.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            while (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(3.5))
            {
                using HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "/api/v1/files", WrongKey);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Interlocked.Increment(ref requests);
            }
        }));
        int limit = (int)TimeProvider.System.GetElapsedTime(start).TotalSeconds + 1;

        Assert.InRange(work.Commands, 2, limit);
        Assert.InRange(work.Connections, 2, limit);
        Assert.True(requests > 10 * limit, $"There were only {requests} requests.");
    }

    // All connections would be in use if each wrong key had its own query. The queries of the wrong keys hang here, so
    // nothing depends on the speed of the test.
    [Fact]
    public async Task FloodOfWrongKeys_LeavesConnectionsForOtherRequests()
    {
        const int connections = 5;
        var released = new TaskCompletionSource();
        bool hangs = true;
        var work = new DatabaseWork(_ => Volatile.Read(ref hangs) ? released.Task : Task.CompletedTask);
        await using WebApplicationFactory<Program> host = CreateHost(work);
        IOptions<PostgreSqlOptions> options = host.Services.GetRequiredService<IOptions<PostgreSqlOptions>>();
        ConnectTo(host, new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
        {
            MaxPoolSize = connections,
            Timeout = 3
        }.ToString());
        Guid owner = await _context.CreateOwnerAsync();
        FileRecord serviceFile = await InsertCleanAsync(factory.ServiceId);
        FileRecord userFile = await InsertCleanAsync(owner);
        using HttpClient client = _context.CreateClient(host);

        Task<HttpResponseMessage[]> flood = SendManyAsync(client, 100);
        try
        {
            await WaitUntilAsync(() => work.KeyChecks > 0, "the wrong keys are checked");
            // Time for the others. Without it, this test could only miss a problem.
            await Task.Delay(TimeSpan.FromSeconds(1));
            Volatile.Write(ref hangs, false);

            for (int number = 0; number < 3 * connections; number++)
            {
                using HttpResponseMessage service = await SendAsync(
                    client, HttpMethod.Get, $"/api/v1/files/{serviceFile.Id}/download", factory.ServiceApiKey);
                Assert.Equal(HttpStatusCode.OK, service.StatusCode);
                using HttpResponseMessage user = await _context.SendAsync(
                    client, HttpMethod.Get, $"/api/v1/files/{userFile.Id}/download", owner);
                Assert.Equal(HttpStatusCode.OK, user.StatusCode);
            }

            using HttpResponseMessage upload = await _context.UploadAsync(client, owner, TestFileContent.Pdf());
            Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
            Assert.False(flood.IsCompleted);
        }
        finally
        {
            released.SetResult();
        }

        Assert.All(await flood, response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
    }

    [Fact]
    public async Task InvalidCredentialsOfAnyKind_CauseNoQueryOfTheirOwn()
    {
        var work = new DatabaseWork();
        await using WebApplicationFactory<Program> host = CreateHost(work);
        using HttpClient client = _context.CreateClient(host);
        Guid fileId = Guid.NewGuid();
        string right = factory.ServiceApiKey;
        (string? Authorization, string[] Keys)[] withoutQuery =
        [
            ("Bearer wrong", []),
            ("Bearer " + _context.CreateToken(Guid.NewGuid()) + "x", []),
            ("Bearer wrong", [WrongKey]),
            ("Bearer wrong", [right]),
            ("Bearer " + new string('a', 20_000), [WrongKey]),
            ("Basic d3Jvbmc6d3Jvbmc=", []),
            (null, [])
        ];
        (string? Authorization, string[] Keys)[] withSharedQuery =
        [
            (null, [WrongKey]),
            (null, [WrongKey, WrongKey]),
            (null, [right, right]),
            (null, [right, WrongKey]),
            (null, [""]),
            (null, ["", right]),
            (null, [right + "x"]),
            (null, [new string('k', 20_000)]),
            ("Basic d3Jvbmc6d3Jvbmc=", [WrongKey])
        ];

        await AssertAllUnauthorizedAsync(withoutQuery);
        Assert.Equal((0, 0), (work.Commands, work.Connections));
        await AssertAllUnauthorizedAsync(withSharedQuery);
        Assert.Equal((1, 1), (work.Commands, work.Connections));

        // A valid login next to a wrong key only costs what the request itself needs.
        using HttpResponseMessage user = await SendWithAsync(
            HttpMethod.Get, "/api/v1/files", "Bearer " + _context.CreateToken(Guid.NewGuid()), [WrongKey]);
        Assert.Equal(HttpStatusCode.OK, user.StatusCode);
        Assert.Equal((2, 1), (work.Commands, work.KeyChecks));

        async Task AssertAllUnauthorizedAsync((string? Authorization, string[] Keys)[] credentials)
        {
            HttpResponseMessage[] responses = await Task.WhenAll(
                from credential in credentials
                from route in FileRoutes(fileId)
                from _ in Enumerable.Range(0, 3)
                select SendWithAsync(route.Method, route.Path, credential.Authorization, credential.Keys));
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
        }

        async Task<HttpResponseMessage> SendWithAsync(HttpMethod method, string path, string? authorization, string[] keys)
        {
            using var request = new HttpRequestMessage(method, path);
            if (authorization is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }

            if (keys.Length > 0)
            {
                request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, keys);
            }

            return await client.SendAsync(request);
        }
    }

    [Fact]
    public async Task DatabaseThatHangs_GetsOneConnectionForAllWrongKeysInEachPeriod()
    {
        using var hanging = new TcpListener(IPAddress.Loopback, 0);
        hanging.Start();
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = _context.CreateClient(host);
        StopDatabase(host, "127.0.0.1", ((IPEndPoint)hanging.LocalEndpoint).Port);
        int logged = CountRejections();

        for (int period = 0; period < 3; period++)
        {
            // The first one starts the check, and then goes away.
            using var gone = new CancellationTokenSource();
            Task<HttpResponseMessage> first = SendAsync(client, HttpMethod.Get, "/api/v1/files", gone.Token, WrongKey);
            using TcpClient connection = await hanging.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Task<HttpResponseMessage[]> others = SendManyAsync(client, 100);
            await gone.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            foreach (HttpResponseMessage response in await others)
            {
                await AssertUnavailableAsync(response, "/api/v1/files");
            }

            Assert.False(hanging.Pending());
            _time.Elapsed += SharedDatabaseCheck.ResultLifetime;
        }

        Assert.Equal(1, CountRejections() - logged);
    }

    [Fact]
    public async Task FirstCallerThatGoesAway_DoesNotStopTheSharedQuery()
    {
        var lost = new TaskCompletionSource();
        var work = new DatabaseWork(token => lost.Task.WaitAsync(token));
        await using WebApplicationFactory<Program> host = CreateHost(work);
        using HttpClient client = _context.CreateClient(host);
        using var gone = new CancellationTokenSource();

        // Directly on the server, so the request is canceled as soon as CancelAsync returns.
        Task first = host.Server.SendAsync(request =>
        {
            request.Request.Scheme = "https";
            request.Request.Method = "GET";
            request.Request.Path = "/api/v1/files";
            request.Request.Headers[ServiceAuthenticationDefaults.HeaderName] = WrongKey;
            request.RequestAborted = gone.Token;
        });
        Task<HttpResponseMessage[]> others;
        try
        {
            await WaitUntilAsync(() => work.KeyChecks > 0, "the first wrong key is checked");
            others = SendManyAsync(client, 100);
            await gone.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        finally
        {
            lost.SetException(new NpgsqlException("lost", new IOException()));
        }

        // The result of the query. If it had been canceled, they would get 401.
        foreach (HttpResponseMessage response in await others)
        {
            await AssertUnavailableAsync(response, "/api/v1/files");
        }

        Assert.Equal((1, 1), (work.Commands, work.Connections));
    }

    [Fact]
    public async Task WrongKey_NoticesTheStartAndTheEndOfAnOutage()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = _context.CreateClient(host);
        await AssertStatusAsync(HttpStatusCode.Unauthorized);

        string working = StopDatabase(host);
        await AssertStatusAsync(HttpStatusCode.Unauthorized);
        _time.Elapsed += SharedDatabaseCheck.ResultLifetime;
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable);

        ConnectTo(host, working);
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable);
        _time.Elapsed += SharedDatabaseCheck.ResultLifetime;
        await AssertStatusAsync(HttpStatusCode.Unauthorized);

        async Task AssertStatusAsync(HttpStatusCode expected)
        {
            using HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "/api/v1/files", WrongKey);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    // The connection to the database can be lost at the same time.
    [Fact]
    public async Task CanceledRequest_IsNoDatabaseError()
    {
        using var client = new CancellationTokenSource();
        var failure = new FailingKeyCheck(() =>
        {
            client.Cancel();
            throw new NpgsqlException("lost", new IOException());
        });
        await using WebApplicationFactory<Program> host = CreateHost(failure);
        string correlationId = Guid.NewGuid().ToString("N");

        await Assert.ThrowsAnyAsync<Exception>(() => host.Server.SendAsync(request =>
        {
            request.Request.Scheme = "https";
            request.Request.Method = "GET";
            request.Request.Path = "/api/v1/files";
            request.Request.Headers[ServiceAuthenticationDefaults.HeaderName] = factory.ServiceApiKey;
            request.Request.Headers["X-Correlation-ID"] = correlationId;
            request.RequestAborted = client.Token;
        }));

        Assert.Equal(1, failure.Runs);
        Assert.DoesNotContain(
            factory.LogMessages,
            message => message.Contains(DatabaseUnavailableMiddleware.ErrorCode, StringComparison.Ordinal)
                && message.Contains(correlationId, StringComparison.Ordinal));
    }

    private static (HttpMethod Method, string Path)[] FileRoutes(Guid fileId) =>
    [
        (HttpMethod.Get, "/api/v1/files"),
        (HttpMethod.Get, "/api/v1/files/usage"),
        (HttpMethod.Get, $"/api/v1/files/{fileId}"),
        (HttpMethod.Get, $"/api/v1/files/{fileId}/download"),
        (HttpMethod.Delete, $"/api/v1/files/{fileId}"),
        (HttpMethod.Post, "/api/v1/files")
    ];

    // The time of the shared check stands still, so its result never depends on the speed of the test.
    private WebApplicationFactory<Program> CreateHost(params IInterceptor[] interceptors) =>
        _context.WithInterceptors(interceptors).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(provider => new SharedDatabaseCheck(
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<IOptions<ServiceAuthenticationOptions>>(),
                _time))));

    private int CountRejections() => factory.LogMessages.Count(
        message => message.StartsWith("A request was rejected", StringComparison.Ordinal));

    // New connections go to the given address. Returns the one of the real database.
    private static string StopDatabase(WebApplicationFactory<Program> host, string address = "127.0.0.1", int port = 1)
    {
        string working = host.Services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString;
        // Without encryption, because Npgsql can open a second connection for another kind of it when the first one times out.
        ConnectTo(host, new NpgsqlConnectionStringBuilder(working)
        {
            Host = address,
            Port = port,
            Timeout = 1,
            GssEncryptionMode = GssEncryptionMode.Disable,
            SslMode = SslMode.Disable
        }.ToString());
        return working;
    }

    private static void ConnectTo(WebApplicationFactory<Program> host, string connectionString) =>
        host.Services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString = connectionString;

    // Each with another wrong key.
    private static Task<HttpResponseMessage[]> SendManyAsync(HttpClient client, int count) =>
        Task.WhenAll(Enumerable.Range(0, count).Select(number =>
            SendAsync(client, HttpMethod.Get, "/api/v1/files", $"{WrongKey}-{number}")));

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        params string[] keys) => SendAsync(client, method, path, CancellationToken.None, keys);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        CancellationToken cancellationToken,
        params string[] keys)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, keys);
        if (method == HttpMethod.Post)
        {
            request.Content = MultipartBody.Create(TestFileContent.Pdf()).ToContent();
        }

        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<string> AssertUnavailableAsync(HttpResponseMessage response, string path)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
        // Everything that the answer says.
        using JsonDocument problem = JsonDocument.Parse(body);
        Assert.Equal(
            [
                "code=DATABASE_UNAVAILABLE",
                "detail=The request could not be completed. Try again later.",
                $"instance={path}",
                "status=503",
                "title=Database is not available",
                "type=https://tools.ietf.org/html/rfc9110#section-15.6.4"
            ],
            problem.RootElement.EnumerateObject()
                .Select(property => $"{property.Name}={property.Value}")
                .Order(StringComparer.Ordinal));
        return body;
    }

    private async Task<FileRecord> InsertCleanAsync(Guid owner)
    {
        byte[] content = TestFileContent.Pdf();
        FileRecord record = NewRecord(owner, FileRecordStatus.Clean, FileStorageState.Clean, content.Length);
        await _context.InsertAsync(record);
        await File.WriteAllBytesAsync(_context.CleanPath(record.Id), content);
        return record;
    }

    private sealed class ManualTime : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;
    }

    // Counts what the requests of one host do in the database. Checks of a key can wait before they start, with their
    // connection already open.
    private sealed class DatabaseWork(Func<CancellationToken, Task>? beforeKeyCheck = null) : DbCommandInterceptor, IDbConnectionInterceptor
    {
        private int _commands;
        private int _keyChecks;
        private int _connections;

        public int Commands => Volatile.Read(ref _commands);

        public int KeyChecks => Volatile.Read(ref _keyChecks);

        public int Connections => Volatile.Read(ref _connections);

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _connections);
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commands);
            if (command.CommandText.Contains("\"AspNetUsers\"", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _keyChecks);
                await (beforeKeyCheck?.Invoke(cancellationToken) ?? Task.CompletedTask);
            }

            return result;
        }
    }

    private sealed class FailingKeyCheck(Action fail) : DbCommandInterceptor
    {
        public int Runs { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"AspNetUsers\"", StringComparison.Ordinal))
            {
                Runs++;
                fail();
            }

            return ValueTask.FromResult(result);
        }
    }
}
