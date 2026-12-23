using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FileSentry.Client;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.UnitTests;

public sealed class FileSentryStorageClientTests
{
    private const string ApiKey = "sdk-test-api-key-that-is-at-least-thirty-two-characters";
    private const string FilesUrl = "https://filesentry.test/root/api/v1/files";

    [Fact]
    public async Task ListFilesPageAsync_FollowsCursorsUntilHeaderIsAbsent()
    {
        var urls = new List<string>();
        using var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("X-Api-Key")));
            urls.Add(request.RequestUri!.AbsoluteUri);
            return urls.Count == 1
                ? Json(FilesJson(2), "next_1-A")
                : Json(FilesJson(1));
        });
        using FileSentryClient client = CreateClient(handler);

        FileMetadataPage first = await client.ListFilesPageAsync(2);
        FileMetadataPage second = await client.ListFilesPageAsync(2, first.NextCursor);

        Assert.Equal(2, first.Files.Count);
        Assert.Equal("next_1-A", first.NextCursor);
        Assert.Single(second.Files);
        Assert.Null(second.NextCursor);
        Assert.Equal([$"{FilesUrl}?limit=2", $"{FilesUrl}?limit=2&cursor=next_1-A"], urls);
    }

    [Fact]
    public async Task ListFilesPageAsync_EscapesCursorFromServer()
    {
        const string hostileCursor = "a&limit=1#/../?x=%41+b";
        string? url = null;
        using var handler = new StubHandler(request =>
        {
            url = request.RequestUri!.AbsoluteUri;
            return url.Contains("cursor", StringComparison.Ordinal)
                ? Json("[]")
                : Json("[]", hostileCursor);
        });
        using FileSentryClient client = CreateClient(handler);

        FileMetadataPage page = await client.ListFilesPageAsync(5);
        await client.ListFilesPageAsync(5, page.NextCursor);

        Assert.Equal(hostileCursor, page.NextCursor);
        Assert.Equal(
            $"{FilesUrl}?limit=5&cursor=a%26limit%3D1%23%2F..%2F%3Fx%3D%2541%2Bb",
            url);
    }

    [Fact]
    public async Task ListFilesPageAsync_AcceptsLongestCursorInBothDirections()
    {
        string cursor = new('c', 512);
        using var handler = new StubHandler(request =>
            request.RequestUri!.Query.Contains("cursor", StringComparison.Ordinal)
                ? Json("[]")
                : Json("[]", cursor));
        using FileSentryClient client = CreateClient(handler);

        FileMetadataPage page = await client.ListFilesPageAsync(1);
        FileMetadataPage last = await client.ListFilesPageAsync(1, page.NextCursor);

        Assert.Null(last.NextCursor);
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("tab\there")]
    [InlineData("caf\u00e9")]
    [InlineData("too-long")]
    [InlineData("repeated")]
    public async Task ListFilesPageAsync_RejectsInvalidCursorHeader(string scenario)
    {
        string[] headers = scenario switch
        {
            "too-long" => [new string('c', 513)],
            "repeated" => ["first", "second"],
            _ => [scenario]
        };
        using var handler = new StubHandler(_ => Json("[]", headers));
        using FileSentryClient client = CreateClient(handler);

        await Assert.ThrowsAsync<FileSentryProtocolException>(() => client.ListFilesPageAsync(1));
    }

    [Fact]
    public async Task ListFilesPageAsync_RejectsCursorThatDoesNotAdvance()
    {
        using var handler = new StubHandler(_ => Json(FilesJson(1), "same"));
        using FileSentryClient client = CreateClient(handler);

        await Assert.ThrowsAsync<FileSentryProtocolException>(
            () => client.ListFilesPageAsync(1, "same"));
    }

    [Fact]
    public async Task ListFilesPageAsync_RejectsMoreFilesThanRequested()
    {
        using var handler = new StubHandler(_ => Json(FilesJson(3)));
        using FileSentryClient client = CreateClient(handler);

        await Assert.ThrowsAsync<FileSentryProtocolException>(() => client.ListFilesPageAsync(2));
    }

    [Fact]
    public async Task ListFilesPageAsync_RejectsInvalidArgumentsWithoutSending()
    {
        using var handler = new StubHandler(_ =>
            throw new InvalidOperationException("No request was expected."));
        using FileSentryClient client = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListFilesPageAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ListFilesPageAsync(-1));
        foreach (string cursor in new[] { "", " ", "a\r\nb", "é", new string('c', 513) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => client.ListFilesPageAsync(1, cursor));
        }
    }

    [Fact]
    public async Task ListFilesPageAsync_FormatsLimitIndependentlyOfCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        string? query = null;
        using var handler = new StubHandler(request =>
        {
            query = request.RequestUri!.Query;
            return Json("[]");
        });
        using FileSentryClient client = CreateClient(handler);
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            await client.ListFilesPageAsync(100);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        Assert.Equal("?limit=100", query);
    }

    [Fact]
    public async Task ListFilesPageAsync_MapsProblemDetails()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"status":400,"title":"Invalid page limit","code":"INVALID_LIMIT"}""",
                Encoding.UTF8,
                "application/problem+json")
        });
        using FileSentryClient client = CreateClient(handler);

        FileSentryApiException exception = await Assert.ThrowsAsync<FileSentryApiException>(
            () => client.ListFilesPageAsync(101));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal("INVALID_LIMIT", exception.Code);
    }

    [Fact]
    public async Task ListFilesAsync_StillRequestsUnpagedListAndIgnoresCursorHeader()
    {
        string? url = null;
        using var handler = new StubHandler(request =>
        {
            url = request.RequestUri!.AbsoluteUri;
            return Json(FilesJson(150), "ignored");
        });
        using FileSentryClient client = CreateClient(handler);

        Assert.Equal(150, (await client.ListFilesAsync()).Count);
        Assert.Equal(FilesUrl, url);
    }

    [Fact]
    public async Task GetStorageUsageAsync_MapsUsage()
    {
        using var handler = new StubHandler(request =>
        {
            Assert.Equal($"{FilesUrl}/usage", request.RequestUri!.AbsoluteUri);
            Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("X-Api-Key")));
            return Json("""{"usedBytes":5000000000,"limitBytes":4000000000,"availableBytes":0}""");
        });
        using FileSentryClient client = CreateClient(handler);

        Assert.Equal(
            new StorageUsage(5_000_000_000, 4_000_000_000, 0),
            await client.GetStorageUsageAsync());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"usedBytes":1,"limitBytes":2}""")]
    [InlineData("""{"usedBytes":-1,"limitBytes":2,"availableBytes":2}""")]
    [InlineData("""{"usedBytes":3,"limitBytes":2,"availableBytes":-1}""")]
    [InlineData("""{"usedBytes":1,"limitBytes":99999999999999999999,"availableBytes":1}""")]
    public async Task GetStorageUsageAsync_RejectsMalformedUsage(string body)
    {
        using var handler = new StubHandler(_ => Json(body));
        using FileSentryClient client = CreateClient(handler);

        await Assert.ThrowsAsync<FileSentryProtocolException>(() => client.GetStorageUsageAsync());
    }

    // The registration documented in the package README.
    [Fact]
    public void DependencyInjection_ResolvesBothInterfacesFromOneTypedClient()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateOptions());
        services
            .AddHttpClient<IFileSentryClient, FileSentryClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false
            });
        services.AddTransient(provider =>
            (IFileSentryStorageClient)provider.GetRequiredService<IFileSentryClient>());
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsType<FileSentryClient>(provider.GetRequiredService<IFileSentryClient>());
        Assert.IsType<FileSentryClient>(provider.GetRequiredService<IFileSentryStorageClient>());
    }

    private static FileSentryClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), CreateOptions());

    private static FileSentryClientOptions CreateOptions() => new()
    {
        BaseAddress = new Uri("https://filesentry.test/root"),
        ApiKey = ApiKey
    };

    private static HttpResponseMessage Json(string body, params string[] nextCursors)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        foreach (string cursor in nextCursors)
        {
            Assert.True(response.Headers.TryAddWithoutValidation("X-Next-Cursor", cursor));
        }

        return response;
    }

    private static string FilesJson(int count) => JsonSerializer.Serialize(
        Enumerable.Range(0, count).Select(index => new
        {
            fileId = Guid.NewGuid(),
            originalFileName = $"file-{index}.pdf",
            sizeBytes = 24,
            sha256 = new string('a', 64),
            detectedMediaType = "application/pdf",
            status = "Clean",
            createdAtUtc = DateTimeOffset.Parse("2026-08-14T10:00:00Z", CultureInfo.InvariantCulture),
            updatedAtUtc = DateTimeOffset.Parse("2026-08-14T10:00:01Z", CultureInfo.InvariantCulture)
        }));

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
