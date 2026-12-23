using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class FileListPagingTests(AuthenticationApiFactory factory)
{
    private const string FilesPath = "/api/v1/files";
    private const string NextCursorHeader = "X-Next-Cursor";
    private static readonly DateTimeOffset BaseTime =
        new(2026, 8, 14, 10, 0, 0, TimeSpan.Zero);

    // This test pins the v1.0.0 contract and passes unchanged against the code before paging
    // existed. It must not be adapted to paging changes.
    [Theory]
    [InlineData("")]
    [InlineData("?unknown=1")]
    public async Task List_WithoutPagingParameters_KeepsExactFullResponse(string query)
    {
        Guid ownerId = await CreateOwnerAsync();
        Guid otherOwnerId = await CreateOwnerAsync();
        // More files than the largest page, in groups that share one creation time.
        List<FileRecord> records = CreateRecords(ownerId, count: 130, filesPerTimestamp: 4);
        await InsertAsync([.. records, .. CreateRecords(otherOwnerId, count: 3, filesPerTimestamp: 1)]);
        using HttpClient client = CreateClient(ownerId);

        using HttpResponseMessage response = await client.GetAsync(FilesPath + query);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.False(response.Headers.Contains(NextCursorHeader));
        string expected = "[" + string.Join(",", InListOrder(records).Select(ExpectedJson)) + "]";
        Assert.Equal(expected, await response.Content.ReadAsStringAsync());
    }

    // The paging index returns rows in list order even if the query forgets the ID tie-breaker,
    // so this checks the query itself without index scans.
    [Fact]
    public async Task List_WithoutIndexScans_KeepsOrderForEqualCreationTimes()
    {
        Guid ownerId = await CreateOwnerAsync();
        List<FileRecord> records = CreateRecords(ownerId, count: 130, filesPerTimestamp: 4);
        await InsertAsync(records);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        FileSentryDbContext dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        FileAccessService service = scope.ServiceProvider.GetRequiredService<FileAccessService>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync();
        await dbContext.Database.ExecuteSqlRawAsync(
            "SET LOCAL enable_indexscan = off; SET LOCAL enable_indexonlyscan = off; SET LOCAL enable_bitmapscan = off;");

        IReadOnlyList<FileMetadataResponse> files =
            await service.ListAsync(ownerId, CancellationToken.None);

        Assert.Equal(
            InListOrder(records).Select(record => record.Id),
            files.Select(file => file.FileId));
    }

    [Fact]
    public async Task List_WithoutPagingParametersAndFiles_ReturnsEmptyArray()
    {
        using HttpClient client = CreateClient(await CreateOwnerAsync());

        using HttpResponseMessage response = await client.GetAsync(FilesPath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains(NextCursorHeader));
        Assert.Equal("[]", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(100)]
    public async Task Pages_ReturnEachFileOnceInListOrder(int limit)
    {
        Guid ownerId = await CreateOwnerAsync();
        Guid otherOwnerId = await CreateOwnerAsync();
        List<FileRecord> records = CreateRecords(ownerId, count: 23, filesPerTimestamp: 5);
        await InsertAsync([.. records, .. CreateRecords(otherOwnerId, count: 23, filesPerTimestamp: 5)]);
        List<FileRecord> expected = InListOrder(records);
        using HttpClient client = CreateClient(ownerId);

        string? cursor = null;
        for (int offset = 0; offset < expected.Count; offset += limit)
        {
            (string body, cursor) = await GetPageAsync(client, limit, cursor);

            Assert.Equal(
                "[" + string.Join(",", expected.Skip(offset).Take(limit).Select(ExpectedJson)) + "]",
                body);
            Assert.Equal(offset + limit < expected.Count, cursor is not null);
        }

        Assert.Null(cursor);
    }

    [Fact]
    public async Task Pages_WithEqualCreationTimes_FollowPostgreSqlUuidOrder()
    {
        Guid ownerId = await CreateOwnerAsync();
        // Each ID stands out in a different byte, so mixed-endian or signed ordering would differ.
        string suffix = ownerId.ToString("N")[..16];
        string[] prefixes =
        [
            "ff00000000000000", "8000000000000000", "7fffffff00000000", "0100000000000000",
            "0000000100000000", "00000000ff000000", "0000000000010000", "00000000000000ff"
        ];
        List<FileRecord> records = [.. prefixes.Select(prefix => CreateRecord(
            ownerId,
            Guid.ParseExact(prefix + suffix, "N"),
            BaseTime))];
        await InsertAsync(records.AsEnumerable().Reverse());
        using HttpClient client = CreateClient(ownerId);

        var fileIds = new List<Guid>();
        string? cursor = null;
        do
        {
            (string body, cursor) = await GetPageAsync(client, 1, cursor);
            fileIds.Add(Assert.Single(ReadFiles(body)).FileId);
        }
        while (cursor is not null && fileIds.Count <= records.Count);

        Assert.Equal(records.Select(record => record.Id), fileIds);
        Assert.Equal(
            fileIds,
            (await client.GetFromJsonAsync<List<FileMetadataResponse>>(FilesPath))!
                .Select(file => file.FileId));
    }

    [Fact]
    public async Task CursorOnly_UsesDefaultPageSize()
    {
        Guid ownerId = await CreateOwnerAsync();
        List<FileRecord> records = CreateRecords(ownerId, count: 60, filesPerTimestamp: 7);
        await InsertAsync(records);
        List<FileRecord> expected = InListOrder(records);
        using HttpClient client = CreateClient(ownerId);
        (_, string? cursor) = await GetPageAsync(client, 5, null);

        using HttpResponseMessage response = await client.GetAsync($"{FilesPath}?cursor={cursor}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            expected.Skip(5).Take(50).Select(record => record.Id),
            ReadFiles(await response.Content.ReadAsStringAsync()).Select(file => file.FileId));
        Assert.Single(response.Headers.GetValues(NextCursorHeader));
    }

    [Fact]
    public async Task Paging_WithoutFiles_ReturnsEmptyLastPage()
    {
        using HttpClient client = CreateClient(await CreateOwnerAsync());

        Assert.Equal(("[]", null), await GetPageAsync(client, 10, null));
    }

    [Fact]
    public async Task ForeignCursor_OnlyPositionsTheCallersOwnList()
    {
        Guid ownerId = await CreateOwnerAsync();
        Guid otherOwnerId = await CreateOwnerAsync();
        FileRecord own = CreateRecord(ownerId, Guid.NewGuid(), BaseTime);
        FileRecord ownNewer = CreateRecord(ownerId, Guid.NewGuid(), BaseTime.AddMinutes(10));
        List<FileRecord> foreign =
        [
            CreateRecord(otherOwnerId, Guid.NewGuid(), BaseTime.AddMinutes(5)),
            CreateRecord(otherOwnerId, Guid.NewGuid(), BaseTime.AddMinutes(-5))
        ];
        await InsertAsync([own, ownNewer, .. foreign]);
        using HttpClient otherClient = CreateClient(otherOwnerId);
        using HttpClient client = CreateClient(ownerId);
        (_, string? foreignCursor) = await GetPageAsync(otherClient, 1, null);
        Assert.NotNull(foreignCursor);

        (string body, string? next) = await GetPageAsync(client, 10, foreignCursor);

        Assert.Equal($"[{ExpectedJson(own)}]", body);
        Assert.Null(next);

        // A cursor naming a file that does not exist behaves identically, so a cursor cannot be
        // used to test whether another owner's file exists.
        string unknownFileCursor = new FileListCursor(
            foreign[0].CreatedAtUtc,
            Guid.NewGuid()).Encode();
        Assert.Equal((body, next), await GetPageAsync(client, 10, unknownFileCursor));
    }

    [Fact]
    public async Task ExtremeCursorPositions_AreHandledByPostgreSql()
    {
        Guid ownerId = await CreateOwnerAsync();
        FileRecord record = CreateRecord(ownerId, Guid.NewGuid(), BaseTime);
        await InsertAsync([record]);
        using HttpClient client = CreateClient(ownerId);

        (string first, _) = await GetPageAsync(
            client,
            1,
            new FileListCursor(DateTimeOffset.MaxValue, Guid.AllBitsSet).Encode());
        (string last, _) = await GetPageAsync(
            client,
            1,
            new FileListCursor(DateTimeOffset.MinValue, Guid.Empty).Encode());

        Assert.Equal($"[{ExpectedJson(record)}]", first);
        Assert.Equal("[]", last);
    }

    [Fact]
    public async Task ChangesBetweenPages_NeitherRepeatNorSkipExistingFiles()
    {
        Guid ownerId = await CreateOwnerAsync();
        List<FileRecord> records = CreateRecords(ownerId, count: 6, filesPerTimestamp: 2);
        await InsertAsync(records);
        List<FileRecord> expected = InListOrder(records);
        using HttpClient client = CreateClient(ownerId);
        (string firstBody, string? cursor) = await GetPageAsync(client, 3, null);

        // A new file arrives, and the file that the cursor points at is purged.
        await InsertAsync([CreateRecord(ownerId, Guid.NewGuid(), BaseTime.AddHours(1))]);
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            Guid purgedId = expected[2].Id;
            Assert.Equal(1, await dbContext.FileRecords
                .Where(record => record.Id == purgedId)
                .ExecuteDeleteAsync());
        }

        (string secondBody, string? end) = await GetPageAsync(client, 3, cursor);

        Assert.Null(end);
        Assert.Equal(
            expected.Select(record => record.Id),
            ReadFiles(firstBody).Concat(ReadFiles(secondBody)).Select(file => file.FileId));
    }

    [Theory]
    [InlineData("?limit=", "INVALID_LIMIT")]
    [InlineData("?limit", "INVALID_LIMIT")]
    [InlineData("?limit=0", "INVALID_LIMIT")]
    [InlineData("?limit=-1", "INVALID_LIMIT")]
    [InlineData("?limit=101", "INVALID_LIMIT")]
    [InlineData("?limit=99999999999999999999", "INVALID_LIMIT")]
    [InlineData("?limit=ten", "INVALID_LIMIT")]
    [InlineData("?limit=1%00", "INVALID_LIMIT")]
    [InlineData("?limit=10&limit=10", "INVALID_LIMIT")]
    [InlineData("?limit=10&LIMIT=20", "INVALID_LIMIT")]
    [InlineData("?limit=0&cursor=bad", "INVALID_LIMIT")]
    [InlineData("?cursor=", "INVALID_CURSOR")]
    [InlineData("?limit=10&cursor=", "INVALID_CURSOR")]
    [InlineData("?limit=10&cursor=not-a-cursor", "INVALID_CURSOR")]
    [InlineData("?cursor=%27%20OR%201%3D1%3B--aaaaaaaaaaaaaaaaaaaaaa", "INVALID_CURSOR")]
    [InlineData("?cursor=AQDjGP3hXapA3knAkSmhTye22ngrs6YvoR", "INVALID_CURSOR")]
    [InlineData("?cursor=AQDjGP3hXapA3knAkSmhTye22ngrs6YvoQ&cursor=AQDjGP3hXapA3knAkSmhTye22ngrs6YvoQ", "INVALID_CURSOR")]
    public async Task InvalidPagingParameters_ReturnStableProblem(string query, string expectedCode)
    {
        using HttpClient client = CreateClient(await CreateOwnerAsync());

        using HttpResponseMessage response = await client.GetAsync(FilesPath + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains(NextCursorHeader));
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(expectedCode, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(FilesPath, problem.RootElement.GetProperty("instance").GetString());
    }

    private static async Task<(string Body, string? NextCursor)> GetPageAsync(
        HttpClient client,
        int limit,
        string? cursor)
    {
        string path = $"{FilesPath}?limit={limit}" + (cursor is null ? "" : $"&cursor={cursor}");
        using HttpResponseMessage response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string? next = response.Headers.TryGetValues(NextCursorHeader, out IEnumerable<string>? values)
            ? Assert.Single(values)
            : null;
        return (await response.Content.ReadAsStringAsync(), next);
    }

    private static List<FileMetadataResponse> ReadFiles(string body) =>
        JsonSerializer.Deserialize<List<FileMetadataResponse>>(body, JsonSerializerOptions.Web)!;

    private static string ExpectedJson(FileRecord record)
    {
        string createdAt = record.CreatedAtUtc.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'+00:00'",
            CultureInfo.InvariantCulture);
        string updatedAt = record.UpdatedAtUtc.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'+00:00'",
            CultureInfo.InvariantCulture);
        return $$"""{"fileId":"{{record.Id:D}}","originalFileName":"{{record.OriginalFileName}}","sizeBytes":{{record.SizeBytes}},"sha256":"{{record.Sha256}}","detectedMediaType":"application/pdf","status":"{{record.Status}}","createdAtUtc":"{{createdAt}}","updatedAtUtc":"{{updatedAt}}"}""";
    }

    // PostgreSQL compares UUIDs byte by byte, which equals ordinal order of their text form.
    private static List<FileRecord> InListOrder(IEnumerable<FileRecord> records) =>
        [.. records
            .OrderByDescending(record => record.CreatedAtUtc)
            .ThenByDescending(record => record.Id.ToString("N"), StringComparer.Ordinal)];

    private static List<FileRecord> CreateRecords(
        Guid ownerId,
        int count,
        int filesPerTimestamp) =>
        [.. Enumerable.Range(0, count).Select(index => CreateRecord(
            ownerId,
            Guid.NewGuid(),
            // Neighbouring groups differ by one microsecond, the precision PostgreSQL stores.
            BaseTime.AddMicroseconds(index / filesPerTimestamp)))];

    private static FileRecord CreateRecord(Guid ownerId, Guid fileId, DateTimeOffset createdAtUtc) => new()
    {
        Id = fileId,
        OwnerId = ownerId,
        OriginalFileName = $"file-{fileId:N}.pdf",
        StorageName = $"{fileId:N}.bin",
        StorageState = FileStorageState.Clean,
        SizeBytes = 100,
        Sha256 = new string('a', 64),
        DetectedMediaType = "application/pdf",
        CorrelationId = fileId.ToString("N"),
        Status = FileRecordStatus.Clean,
        CreatedAtUtc = createdAtUtc,
        UpdatedAtUtc = createdAtUtc.AddSeconds(1)
    };

    private async Task InsertAsync(IEnumerable<FileRecord> records)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.FileRecords.AddRange(records);
        await dbContext.SaveChangesAsync();
    }

    private async Task<Guid> CreateOwnerAsync()
    {
        Guid ownerId = Guid.NewGuid();
        string email = $"paging-{ownerId:N}@example.com";
        using IServiceScope scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.Users.Add(new ApplicationUser
        {
            Id = ownerId,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();
        return ownerId;
    }

    private HttpClient CreateClient(Guid ownerId)
    {
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        var token = new JwtSecurityToken(
            factory.Issuer,
            factory.Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, ownerId.ToString())],
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(factory.SigningKey)),
                SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }
}
