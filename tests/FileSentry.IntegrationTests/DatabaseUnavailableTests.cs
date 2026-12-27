using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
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

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Theory]
    // Nothing listens on this port, and this name does not exist.
    [InlineData("127.0.0.1", 1)]
    [InlineData("leaked-host.invalid", 5432)]
    public async Task ServiceKey_GetsTheSameAnswer_WhetherItIsRightOrWrong(string databaseHost, int port)
    {
        await using WebApplicationFactory<Program> host = _context.WithInterceptors();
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

        ConnectTo(host, working);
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
        await using WebApplicationFactory<Program> host = _context.WithInterceptors(failure);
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
        await using WebApplicationFactory<Program> host = _context.WithInterceptors();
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
        await using WebApplicationFactory<Program> host = _context.WithInterceptors();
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
        await using WebApplicationFactory<Program> host = _context.WithInterceptors(failure);
        using HttpClient client = _context.CreateClient(host);

        await Assert.ThrowsAsync<PostgresException>(
            () => SendAsync(client, HttpMethod.Get, "/api/v1/files", factory.ServiceApiKey));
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
        await using WebApplicationFactory<Program> host = _context.WithInterceptors(failure);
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

    // New connections go to the given address. Returns the one of the real database.
    private static string StopDatabase(WebApplicationFactory<Program> host, string address = "127.0.0.1", int port = 1)
    {
        string working = host.Services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString;
        ConnectTo(host, new NpgsqlConnectionStringBuilder(working) { Host = address, Port = port }.ToString());
        return working;
    }

    private static void ConnectTo(WebApplicationFactory<Program> host, string connectionString) =>
        host.Services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString = connectionString;

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        params string[] keys)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, keys);
        if (method == HttpMethod.Post)
        {
            request.Content = MultipartBody.Create(TestFileContent.Pdf()).ToContent();
        }

        return await client.SendAsync(request);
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
