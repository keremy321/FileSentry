using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FileSentry.IntegrationTests;

// Compares Full with v1.2.4, the last release before the modes. The files in Baselines/v1.2.4 were created by
// running this class with the source code of the tag v1.2.4, and it passes there without a change. A failure lists
// the different lines. Change a baseline only if the owner wants Full to differ, and then only these lines.
[Collection(AuthenticationApiCollection.Name)]
public sealed partial class FullCompatibilityTests(AuthenticationApiFactory factory)
{
    private const string UnusedId = "00000000-0000-4000-8000-000000000000";
    private const string Password = "Baseline-Password-1!";

    [Fact]
    public async Task Routes_AreTheSameAsBefore()
    {
        IServiceProvider services = factory.Services;
        var lines = new List<string>();
        foreach (RouteEndpoint endpoint in services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .Cast<RouteEndpoint>())
        {
            string methods = string.Join(
                ',', endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"]);
            lines.Add($"{methods} /{endpoint.RoutePattern.RawText!.TrimStart('/')} | {DescribeAccess(endpoint)}"
                + $" | rate limit: {DescribeRateLimit(endpoint)} | size limit: {DescribeSizeLimit(endpoint)}"
                + $" | {DescribeFilters(endpoint)}");
        }

        var schemes = services.GetRequiredService<IAuthenticationSchemeProvider>();
        foreach (AuthenticationScheme scheme in await schemes.GetAllSchemesAsync())
        {
            lines.Add($"authentication scheme {scheme.Name}: {scheme.HandlerType.Name}");
        }

        lines.Add($"authentication by default: {(await schemes.GetDefaultAuthenticateSchemeAsync())?.Name}");
        lines.Add($"challenge by default: {(await schemes.GetDefaultChallengeSchemeAsync())?.Name}");
        AuthorizationOptions authorization = services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        lines.Add($"authorization by default: {string.Join(", ", authorization.DefaultPolicy.Requirements)}");
        lines.Add($"authorization without an attribute: {authorization.FallbackPolicy?.ToString() ?? "none"}");

        long? bodyLimit = services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize;
        lines.Add($"request size limit by default: {bodyLimit?.ToString(CultureInfo.InvariantCulture) ?? "none"}");

        AssertUnchanged("routes.txt", lines.Order(StringComparer.Ordinal));
    }

    // The names, types, and defaults of all settings, as an installation without any own setting gets them.
    // StartupValidationTests and JwtStartupTests cover the values that are refused.
    [Fact]
    public void Settings_AreTheSameAsBefore()
    {
        IConfigurationRoot defaults = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            .Build();
        List<string> lines = [.. defaults.AsEnumerable()
            .Where(setting => setting.Value is not null)
            .Select(setting => $"appsettings.json {setting.Key} = {setting.Value}")];
        foreach (Type type in typeof(Program).Assembly.GetTypes())
        {
            if (type.GetField("SectionName")?.GetRawConstantValue() is not string section
                || section.StartsWith("FileSentry:Lite", StringComparison.Ordinal))
            {
                continue;
            }

            object options = Activator.CreateInstance(type)!;
            defaults.GetSection(section).Bind(options);
            foreach (PropertyInfo property in type.GetProperties().Where(property => property.CanWrite))
            {
                string value = property.GetValue(options) switch
                {
                    null => "not set",
                    "" or ICollection { Count: 0 } => "empty",
                    object other => Convert.ToString(other, CultureInfo.InvariantCulture)!
                };
                lines.Add($"{section}:{property.Name} ({property.PropertyType.ToString().Replace("System.", "")}) = {value}");
            }
        }

        AssertUnchanged("settings.txt", lines.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Answers_AreTheSameAsBefore()
    {
        string email = $"baseline-{Guid.NewGuid():N}@example.test";
        string wrongKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        string token = "";
        var lines = new List<string>();
        using HttpClient client = factory.CreateClient(new() { AllowAutoRedirect = false });

        foreach (string path in new[] { "/health/live", "/health/ready", "/api/v1", "/api/v1/unknown", "/openapi/v1.json" })
        {
            await SendAsync("nobody", HttpMethod.Get, path);
        }

        // Lite will have this route. Full must not know it, also with a valid key.
        await SendAsync("service key", HttpMethod.Post, "/api/v1/scans", Upload("a.pdf", TestFileContent.Pdf()));

        foreach ((HttpMethod method, string path) in new[]
        {
            (HttpMethod.Post, "/api/v1/files"),
            (HttpMethod.Get, "/api/v1/files"),
            (HttpMethod.Get, "/api/v1/files/usage"),
            (HttpMethod.Get, $"/api/v1/files/{UnusedId}"),
            (HttpMethod.Get, $"/api/v1/files/{UnusedId}/download"),
            (HttpMethod.Delete, $"/api/v1/files/{UnusedId}"),
            (HttpMethod.Get, "/api/v1/auth/me")
        })
        {
            await SendAsync("nobody", method, path);
            await SendAsync("wrong key", method, path);
            await SendAsync("wrong token", method, path);
            await SendAsync("wrong token and service key", method, path);
            // Other tests use the service key too, so only answers that do not depend on its files.
            if (path != "/api/v1/files/usage")
            {
                await SendAsync("service key", method, path == "/api/v1/files" && method == HttpMethod.Get ? path + "?limit=0" : path);
            }
        }

        object credentials = new { email, password = Password };
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", JsonContent.Create(credentials));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", JsonContent.Create(credentials));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", JsonContent.Create(new { email = "", password = "" }));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", JsonContent.Create(new { email = "x" + email, password = "weak" }));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", new StringContent("{", Encoding.UTF8, "application/json"));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/register", new StringContent("text"));
        await SendAsync("nobody", HttpMethod.Get, "/api/v1/auth/register");
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { email, password = "wrong" }));
        await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { email = "", password = "" }));
        using JsonDocument login = JsonDocument.Parse(
            await SendAsync("nobody", HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(credentials)));
        token = login.RootElement.GetProperty("accessToken").GetString()!;
        using JsonDocument user = JsonDocument.Parse(await SendAsync("user", HttpMethod.Get, "/api/v1/auth/me"));
        Guid userId = user.RootElement.GetProperty("userId").GetGuid();
        await SendAsync("user and service key", HttpMethod.Get, "/api/v1/auth/me");

        await SendAsync("user", HttpMethod.Get, "/api/v1/files");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files?limit=1");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files?cursor=wrong");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files/not-an-id");
        await SendAsync("user", HttpMethod.Put, "/api/v1/files");
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", new StringContent("text"));
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("a.exe", TestFileContent.Pdf()));
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("a.png", TestFileContent.Pdf()));
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("a.docx", TestFileContent.GenericZip()));
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("a.pdf", []));
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("a.pdf", [.. TestFileContent.Pdf(), .. new byte[10 * 1024 * 1024]]));
        MultipartFormDataContent twoFiles = Upload("a.pdf", TestFileContent.Pdf());
        twoFiles.Add(new ByteArrayContent(TestFileContent.Pdf()), "file", "b.pdf");
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", twoFiles);
        await SendAsync("user", HttpMethod.Post, "/api/v1/files", new ByteArrayContent([]));

        using JsonDocument upload = JsonDocument.Parse(
            await SendAsync("user", HttpMethod.Post, "/api/v1/files", Upload("../a.pdf", TestFileContent.Pdf())));
        Guid fileId = upload.RootElement.GetProperty("fileId").GetGuid();
        await SendAsync("user", HttpMethod.Get, $"/api/v1/files/{fileId}");
        await SendAsync("user", HttpMethod.Get, $"/api/v1/files/{fileId}/download");
        await SendAsync("service key", HttpMethod.Get, $"/api/v1/files/{fileId}");
        await SendAsync("service key", HttpMethod.Get, $"/api/v1/files/{fileId}/download");
        await SendAsync("service key", HttpMethod.Delete, $"/api/v1/files/{fileId}");

        Guid cleanId = await AddCleanFileAsync(userId);
        await SendAsync("user", HttpMethod.Get, "/api/v1/files");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files?limit=1");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files/usage");
        await SendAsync("user", HttpMethod.Get, $"/api/v1/files/{cleanId}/download");
        await SendAsync("service key", HttpMethod.Get, $"/api/v1/files/{cleanId}/download");
        await SendAsync("user", HttpMethod.Delete, $"/api/v1/files/{cleanId}");
        await SendAsync("user", HttpMethod.Delete, $"/api/v1/files/{cleanId}");
        await SendAsync("user", HttpMethod.Get, $"/api/v1/files/{cleanId}/download");
        await SendAsync("user", HttpMethod.Delete, $"/api/v1/files/{fileId}");
        await SendAsync("user", HttpMethod.Get, "/api/v1/files/usage");

        AssertUnchanged("answers.txt", lines);

        async Task<string> SendAsync(string caller, HttpMethod method, string path, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            if (caller.Contains("service key"))
            {
                request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, factory.ServiceApiKey);
            }

            if (caller == "wrong key")
            {
                request.Headers.Add(ServiceAuthenticationDefaults.HeaderName, wrongKey);
            }

            if (caller.StartsWith("user", StringComparison.Ordinal))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (caller.StartsWith("wrong token", StringComparison.Ordinal))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
            }

            using HttpResponseMessage response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            IEnumerable<string> headers = response.Headers.Concat(response.Content.Headers)
                .OrderBy(header => header.Key, StringComparer.Ordinal)
                .Select(header => $"{header.Key}: {string.Join(", ", header.Value)}");
            // One line for each answer. The path keeps the ID that nobody has, the others are replaced.
            lines.Add(Replace($"{caller}: {method} {path} -> {(int)response.StatusCode}"
                + $" [{string.Join("; ", headers)}] {body.ReplaceLineEndings("\\n")}".TrimEnd(), email));
            return body;
        }
    }

    // What the request and its time decide is replaced by its kind.
    private static string Replace(string answer, string email)
    {
        answer = answer.Replace(email, "{email}", StringComparison.Ordinal);
        answer = CorrelationId().Replace(answer, "X-Correlation-ID: {id}");
        answer = TraceId().Replace(answer, "\"traceId\":\"{id}\"");
        answer = Token().Replace(answer, "{token}");
        answer = Id().Replace(answer, match => match.Value == UnusedId ? "{unused id}" : "{id}");
        answer = NextCursor().Replace(answer, "X-Next-Cursor: {cursor}");
        return Time().Replace(answer, "{time}");
    }

    private static MultipartFormDataContent Upload(string name, byte[] content) =>
        new("baseline") { { new ByteArrayContent(content), "file", name } };

    private async Task<Guid> AddCleanFileAsync(Guid ownerId)
    {
        byte[] content = TestFileContent.Pdf();
        using IServiceScope scope = factory.Services.CreateScope();
        var storagePaths = scope.ServiceProvider.GetRequiredService<StoragePathProvider>();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        Guid id = Guid.NewGuid();
        string storageName = storagePaths.CreateStorageName(id);
        await File.WriteAllBytesAsync(storagePaths.GetCleanPath(storageName), content);
        dbContext.FileRecords.Add(new FileRecord
        {
            Id = id,
            OwnerId = ownerId,
            OriginalFileName = "clean.pdf",
            StorageName = storageName,
            StorageState = FileStorageState.Clean,
            SizeBytes = content.LongLength,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
            DetectedMediaType = "application/pdf",
            CorrelationId = id.ToString("N"),
            Status = FileRecordStatus.Clean,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();
        return id;
    }

    private static string DescribeAccess(Endpoint endpoint)
    {
        // As in the framework, this one wins over all others.
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return "anonymous";
        }

        string[] rules = [.. endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(rule =>
            $"policy={rule.Policy ?? "default"} roles={rule.Roles ?? "any"} schemes={rule.AuthenticationSchemes ?? "default"}")];
        return rules.Length == 0 ? "no rule" : $"signed in, {string.Join(" + ", rules)}";
    }

    private static string DescribeRateLimit(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<DisableRateLimitingAttribute>() is not null
            ? "disabled"
            : endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName ?? "none";

    private static string DescribeSizeLimit(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>() is not { } limit
            ? "default"
            : limit.MaxRequestBodySize?.ToString(CultureInfo.InvariantCulture) ?? "none";

    private static string DescribeFilters(Endpoint endpoint) =>
        "filters: " + string.Join(", ", endpoint.Metadata
            .Where(item => item.GetType().Assembly == typeof(Program).Assembly)
            .Select(item => item.GetType().Name)
            .DefaultIfEmpty("none"));

    private static void AssertUnchanged(string file, IEnumerable<string> actualLines)
    {
        string[] expected = [.. ClamAvContainerFixture.ReadRepositoryFile(
            "tests", "FileSentry.IntegrationTests", "Baselines", "v1.2.4", file)];
        string[] actual = [.. actualLines];
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            Assert.Fail($"""
                Full differs from v1.2.4 in {file}.
                Only in v1.2.4:
                {string.Join('\n', expected.Except(actual))}
                Only now:
                {string.Join('\n', actual.Except(expected))}
                If both lists are empty, only the order or the number of equal lines differs.
                """);
        }
    }

    [GeneratedRegex("X-Correlation-ID: [0-9a-f]{32}")]
    private static partial Regex CorrelationId();

    [GeneratedRegex("\"traceId\":\"[^\"]+\"")]
    private static partial Regex TraceId();

    [GeneratedRegex(@"\beyJ[\w-]+\.[\w-]+\.[\w-]+")]
    private static partial Regex Token();

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Id();

    [GeneratedRegex(@"X-Next-Cursor: [\w-]+")]
    private static partial Regex NextCursor();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|\+00:00)")]
    private static partial Regex Time();
}
