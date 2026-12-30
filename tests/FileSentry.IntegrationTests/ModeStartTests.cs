using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace FileSentry.IntegrationTests;

// Starts the published API with settings from the real sources. ModeSelectionTests covers the rules.
public sealed class ModeStartTests(PublishedApi api) : IClassFixture<PublishedApi>
{
    private const string Value = "the-value-of-the-operator";

    [Theory]
    [InlineData("FileSentry__Mode", "lite")]
    [InlineData("FileSentry__Mode", "")]
    [InlineData("FileSentry:Mode", Value)]
    [InlineData("FILESENTRY__MODE", "FULL")]
    [InlineData("ASPNETCORE_FileSentry__Mode", "lite")]
    [InlineData("DOTNET_FileSentry__Mode", "1")]
    public Task WrongMode_InTheEnvironment_StopsTheStart(string name, string value) =>
        AssertStopsAsync("FileSentry:Mode must be exactly Full or Lite", new() { [name] = value });

    [Theory]
    [InlineData("--FileSentry:Mode=lite")]
    [InlineData("--FileSentry:Mode")]
    [InlineData("--migrate --FileSentry:Mode=" + Value)]
    public Task WrongMode_OnTheCommandLine_StopsTheStart(string arguments) =>
        AssertStopsAsync("FileSentry:Mode must be exactly Full or Lite", [], arguments);

    [Theory]
    [InlineData("""{ "FileSentry": { "Mode": "lite" } }""")]
    [InlineData("""{ "FileSentry": { "Mode": null } }""")]
    [InlineData("""{ "FileSentry": { "Mode": ["Lite"] } }""")]
    [InlineData("""{ "FileSentry:Mode": "" }""")]
    public Task WrongMode_InAFile_StopsTheStart(string content) => AssertStopsAsync(
        "FileSentry:Mode must be exactly Full or Lite", [], files: new() { ["appsettings.Production.json"] = content });

    [Theory]
    [InlineData("Storage__RootPath", Value, "Storage:RootPath")]
    [InlineData("storage__rootpath", Value, "storage:rootpath")]
    [InlineData("Storage:RootPath", Value, "Storage:RootPath")]
    // The same as the default, and empty as Compose passes it.
    [InlineData("StorageMaintenance__Mode", "ReportOnly", "StorageMaintenance:Mode")]
    [InlineData("ScanBacklog__MaximumWaitingFiles", "", "ScanBacklog:MaximumWaitingFiles")]
    [InlineData("ASPNETCORE_Jwt__SigningKey", Value, "Jwt:SigningKey")]
    [InlineData("DOTNET_StorageQuota__DefaultOwnerQuotaBytes", Value, "StorageQuota:DefaultOwnerQuotaBytes")]
    [InlineData("ConnectionStrings__PostgreSql", Value, "ConnectionStrings:PostgreSql")]
    // .NET reads this one as a connection string too.
    [InlineData("CUSTOMCONNSTR_PostgreSql", Value, "ConnectionStrings:PostgreSql")]
    public Task Lite_WithASettingOfFull_InTheEnvironment_DoesNotStart(string name, string value, string expected) =>
        AssertStopsAsync(
            $"belong only to the other mode: {expected}", new() { ["FileSentry__Mode"] = "Lite", [name] = value });

    [Theory]
    [InlineData("--Storage:RootPath=" + Value, "Storage:RootPath")]
    [InlineData("/Jwt:SigningKey " + Value, "Jwt:SigningKey")]
    [InlineData("--Storage:RootPath", "Storage:RootPath")]
    [InlineData("--ConnectionStrings__PostgreSql=" + Value, "ConnectionStrings:PostgreSql")]
    public Task Lite_WithASettingOfFull_OnTheCommandLine_DoesNotStart(string arguments, string expected) =>
        AssertStopsAsync(
            $"belong only to the other mode: {expected}", [], $"--FileSentry:Mode=Lite {arguments}");

    [Theory]
    [InlineData("Production")]
    [InlineData("Customer")]
    public Task Lite_WithASettingOfFull_InAFileOfTheOperator_DoesNotStart(string environment) => AssertStopsAsync(
        "belong only to the other mode: Jwt:SigningKey",
        new() { ["ASPNETCORE_ENVIRONMENT"] = environment, ["FileSentry__Mode"] = "Lite" },
        files: new() { [$"appsettings.{environment}.json"] = $$"""{ "Jwt": { "SigningKey": "{{Value}}" } }""" });

    [Fact]
    public Task Lite_WithAChangedDefaultOfFull_DoesNotStart() => AssertStopsAsync(
        "belong only to the other mode: Storage:RootPath.",
        new() { ["FileSentry__Mode"] = "Lite" },
        files: new() { ["appsettings.json"] = api.ReadDefaults().Replace("../../data", Value) });

    [Theory]
    [InlineData("--migrate")]
    [InlineData("--migrate=true")]
    [InlineData("--accept-storage " + Value)]
    [InlineData("--check-documents")]
    public Task Lite_WithACommandOfFull_DoesNotStart(string arguments) => AssertStopsAsync(
        "belongs only to the mode Full", new() { ["FileSentry__Mode"] = "Lite" }, arguments);

    [Theory]
    [InlineData(null)]
    [InlineData("Full")]
    public async Task Full_WithASettingOfLite_DoesNotStart(string? mode)
    {
        Dictionary<string, string> environment = mode is null ? [] : new() { ["FileSentry__Mode"] = mode };

        await AssertStopsAsync(
            "belong only to the other mode: FileSentry:Lite:Any", new(environment) { ["FileSentry__Lite__Any"] = Value });
        await AssertStopsAsync(
            "belong only to the other mode: FileSentry:Lite:Any", environment, "--FileSentry:Lite:Any=" + Value);
        // The mode Full itself is accepted, and only its own required settings are missing.
        await AssertStopsAsync("'ConnectionStrings:PostgreSql' is missing", environment);
    }

    // All sources of the mode, with nothing else than the defaults that are in the image.
    [Theory]
    [InlineData("FileSentry__Mode", null, null)]
    [InlineData("ASPNETCORE_FileSentry__Mode", null, null)]
    [InlineData(null, "--FileSentry:Mode=Lite", null)]
    [InlineData(null, null, "appsettings.Production.json")]
    [InlineData(null, null, "appsettings.json")]
    public async Task Lite_StartsWithTheDefaultsOfTheImage(string? variable, string? argument, string? file)
    {
        const string mode = """{ "FileSentry": { "Mode": "Lite" }""";
        await using PublishedApi.Run run = await api.StartAsync(
            variable is null ? new Dictionary<string, string>() : new() { [variable] = "Lite" },
            argument is null ? null : [argument],
            file switch
            {
                null => null,
                "appsettings.json" => new Dictionary<string, string> { [file] = $"{mode},{api.ReadDefaults().TrimStart()[1..]}" },
                _ => new Dictionary<string, string> { [file] = mode + "}" }
            });

        using var client = new HttpClient { BaseAddress = GetAddress(run) };
        Assert.Equal("Healthy", await client.GetStringAsync("/health/live"));
    }

    [Fact]
    public async Task Lite_AnswersNoRouteOfFull_AndUsesNeitherFilesNorConnections()
    {
        using var clamAv = new TcpListener(IPAddress.Loopback, 0);
        clamAv.Start();
        string key = new('k', 48);
        await using PublishedApi.Run run = await api.StartAsync(new Dictionary<string, string>
        {
            ["FileSentry__Mode"] = "Lite",
            // OpenAPI exists only there. Full would also redirect to HTTPS.
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["ASPNETCORE_HTTPS_PORT"] = "443",
            ["ClamAV__Host"] = "127.0.0.1",
            // Nothing scans yet, so nothing measures this directory either.
            ["ClamAV__TemporaryDirectory"] = "/does-not-exist",
            ["ClamAV__Port"] = ((IPEndPoint)clamAv.LocalEndpoint).Port.ToString(),
            ["ServiceAuthentication__Enabled"] = "true",
            ["ServiceAuthentication__ServiceId"] = Guid.NewGuid().ToString(),
            ["ServiceAuthentication__ServiceName"] = "client",
            ["ServiceAuthentication__ApiKey"] = key
        });
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = GetAddress(run) };

        string[] paths = [.. ClamAvContainerFixture.ReadRepositoryFile(
                "tests", "FileSentry.IntegrationTests", "Baselines", "v1.2.4", "routes.txt")
            .Where(line => line.Contains(" /"))
            .Select(line => line.Split(' ')[1].Replace("{fileId:guid}", Guid.NewGuid().ToString()))
            .Append("/openapi/v1.json")
            .Append("/")
            .Distinct()];
        Assert.Contains("/api/v1/files", paths);
        Assert.Contains("/health/live", paths);
        foreach (string path in paths.Where(path => path != "/health/live"))
        {
            foreach (string method in new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" })
            {
                foreach ((string name, string value) in new[]
                {
                    ("Accept", "*/*"),
                    ("X-Api-Key", key),
                    ("X-Api-Key", "wrong"),
                    ("Authorization", "Bearer eyJhbGciOiJub25lIn0.e30."),
                    ("X-Forwarded-Proto", "https"),
                    ("X-Forwarded-Prefix", "/health/live"),
                    ("X-Original-URL", "/health/live"),
                    ("X-HTTP-Method-Override", "GET"),
                    ("Upgrade-Insecure-Requests", "1"),
                    ("Access-Control-Request-Method", "POST")
                })
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), path);
                    request.Headers.TryAddWithoutValidation(name, value);
                    request.Headers.TryAddWithoutValidation("Origin", "https://example.test");
                    if (method is "POST" or "PUT" or "PATCH")
                    {
                        request.Content = new ByteArrayContent(TestFileContent.Pdf());
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    }

                    using HttpResponseMessage response = await client.SendAsync(request);
                    Assert.True(
                        response.StatusCode == HttpStatusCode.NotFound,
                        $"{method} {path} with {name} was answered with {response.StatusCode}.");
                    Assert.Empty(await response.Content.ReadAsByteArrayAsync());
                }
            }
        }

        Assert.Equal("Healthy", await client.GetStringAsync("/health/live"));
        Assert.False(clamAv.Pending());
        Assert.Empty(run.CreatedFiles);
        Assert.DoesNotContain(key, run.Output);
    }

    // The server asks for the body with "100 Continue" as soon as something reads it.
    [Theory]
    [InlineData("/api/v1/files")]
    [InlineData("/api/v1/scans")]
    public async Task Lite_AnswersWithoutReadingTheBody(string path)
    {
        await using PublishedApi.Run run = await api.StartAsync(new Dictionary<string, string> { ["FileSentry__Mode"] = "Lite" });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, GetAddress(run).Port);
        await using NetworkStream stream = client.GetStream();

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: localhost\r\nContent-Type: multipart/form-data; boundary=x\r\n"
            + "Content-Length: 1000\r\nExpect: 100-continue\r\n\r\n"));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.Equal("HTTP/1.1 404 Not Found", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public Task Lite_WithForwardedHeadersOfTheFramework_DoesNotStart() => AssertStopsAsync(
        "ASPNETCORE_FORWARDEDHEADERS_ENABLED",
        new() { ["FileSentry__Mode"] = "Lite", ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true" });

    // .NET keeps any one of the two, so without its own check this start fails only sometimes.
    [Fact]
    public Task TwoVariablesForTheMode_StopTheStart() => AssertStopsAsync(
        "FileSentry:Mode is set to different modes",
        new() { ["FileSentry__Mode"] = "Lite", ["FILESENTRY__MODE"] = "Full" });

    private async Task AssertStopsAsync(
        string message,
        Dictionary<string, string> environment,
        string? arguments = null,
        Dictionary<string, string>? files = null)
    {
        await using PublishedApi.Run run = await api.StartAsync(environment, arguments?.Split(' '), files);

        Assert.Null(run.Address);
        Assert.Contains(message, run.Output);
        Assert.DoesNotContain(Value, run.Output);
        Assert.Empty(run.CreatedFiles);
    }

    private static Uri GetAddress(PublishedApi.Run run)
    {
        Assert.True(run.Address is not null, run.Output);
        return run.Address;
    }
}
