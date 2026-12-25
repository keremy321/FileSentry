using System.Globalization;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FileSentry.IntegrationTests;

[Collection(AuthenticationApiCollection.Name)]
public sealed class ClientSdkIntegrationTests(AuthenticationApiFactory factory)
{
    [Fact]
    public async Task SdkUpload_WaitsForClean_DownloadsByteIdentically_AndDeletes()
    {
        using WebApplicationFactory<Program> workerFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ScannerWorker:Enabled"] = "true",
                    ["ScannerWorker:PollingIntervalMilliseconds"] = "100"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IClamAvClient>();
                services.AddSingleton<IClamAvClient, AlwaysCleanClamAvClient>();
            });
        });
        using HttpClient httpClient = workerFactory.CreateClient(
            new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });
        using var client = new FileSentryClient(httpClient, new FileSentryClientOptions
        {
            BaseAddress = httpClient.BaseAddress!,
            ApiKey = factory.ServiceApiKey,
            PollingInterval = TimeSpan.FromMilliseconds(100),
            ScanTimeout = TimeSpan.FromSeconds(10)
        });
        byte[] expected = TestFileContent.Pdf();
        Guid? fileId = null;

        try
        {
            using var uploadContent = new MemoryStream(expected);
            FileUpload upload = await client.UploadAsync(uploadContent, "sdk-clean.pdf");
            fileId = upload.FileId;
            Assert.Equal(FileStatus.PendingScan, upload.Status);

            FileMetadata scanned = await client.WaitForScanAsync(upload.FileId);
            Assert.Equal(FileStatus.Clean, scanned.Status);

            await using Stream download = await client.DownloadAsync(upload.FileId);
            using var downloaded = new MemoryStream();
            await download.CopyToAsync(downloaded);
            Assert.Equal(expected, downloaded.ToArray());

            await client.DeleteAsync(upload.FileId);
            fileId = null;
        }
        finally
        {
            if (fileId is Guid remainingFileId)
            {
                await client.DeleteAsync(remainingFileId);
            }
        }
    }

    [Fact]
    public async Task SdkPagesAndUsage_MatchFullListAndQuotaEnforcement()
    {
        byte[] content = TestFileContent.Pdf();
        using HttpClient defaultHttpClient = CreateHttpClient(factory);
        using FileSentryClient defaultClient = CreateSdkClient(defaultHttpClient);
        long existingBytes = (await defaultClient.GetStorageUsageAsync()).UsedBytes;
        // Room for exactly three more files.
        long quotaBytes = existingBytes + (3 * content.LongLength);
        using WebApplicationFactory<Program> quotaFactory = WithServiceQuota(quotaBytes);
        using HttpClient httpClient = CreateHttpClient(quotaFactory);
        using FileSentryClient client = CreateSdkClient(httpClient);
        var uploadedIds = new List<Guid>();

        try
        {
            for (int remaining = 3; remaining > 0; remaining--)
            {
                StorageUsage before = await client.GetStorageUsageAsync();
                Assert.Equal(quotaBytes, before.LimitBytes);
                Assert.Equal(remaining * content.LongLength, before.AvailableBytes);
                using var upload = new MemoryStream(content);
                uploadedIds.Add((await client.UploadAsync(upload, "sdk-page.pdf")).FileId);
            }

            Assert.Equal(
                new StorageUsage(quotaBytes, quotaBytes, 0),
                await client.GetStorageUsageAsync());
            using var rejected = new MemoryStream(content);
            FileSentryApiException quotaError = await Assert.ThrowsAsync<FileSentryApiException>(
                () => client.UploadAsync(rejected, "sdk-page.pdf"));
            Assert.Equal("STORAGE_QUOTA_EXCEEDED", quotaError.Code);

            IReadOnlyList<FileMetadata> all = await client.ListFilesAsync();
            Assert.Equal(uploadedIds.AsEnumerable().Reverse(), all.Take(3).Select(file => file.FileId));
            var paged = new List<FileMetadata>();
            string? cursor = null;
            do
            {
                FileMetadataPage page = await client.ListFilesPageAsync(2, cursor);
                Assert.InRange(page.Files.Count, 1, 2);
                paged.AddRange(page.Files);
                cursor = page.NextCursor;
            }
            while (cursor is not null);

            Assert.Equal(all, paged);

            // The same owner after an operator lowers the quota below current usage.
            using WebApplicationFactory<Program> loweredFactory = WithServiceQuota(1);
            using HttpClient loweredHttpClient = CreateHttpClient(loweredFactory);
            using FileSentryClient loweredClient = CreateSdkClient(loweredHttpClient);
            Assert.Equal(
                new StorageUsage(quotaBytes, 1, 0),
                await loweredClient.GetStorageUsageAsync());
        }
        finally
        {
            foreach (Guid fileId in uploadedIds)
            {
                await defaultClient.DeleteAsync(fileId);
            }
        }

        Assert.Equal(existingBytes, (await defaultClient.GetStorageUsageAsync()).UsedBytes);
    }

    [Fact]
    public async Task SdkPaging_ReportsStableErrorCodes()
    {
        using HttpClient httpClient = CreateHttpClient(factory);
        using FileSentryClient client = CreateSdkClient(httpClient);

        FileSentryApiException limitError = await Assert.ThrowsAsync<FileSentryApiException>(
            () => client.ListFilesPageAsync(101));
        FileSentryApiException cursorError = await Assert.ThrowsAsync<FileSentryApiException>(
            () => client.ListFilesPageAsync(10, "&limit=1"));

        Assert.Equal("INVALID_LIMIT", limitError.Code);
        Assert.Equal("INVALID_CURSOR", cursorError.Code);
    }

    private WebApplicationFactory<Program> WithServiceQuota(long quotaBytes) =>
        factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"StorageQuota:OwnerOverrides:{factory.ServiceId}"] =
                        quotaBytes.ToString(CultureInfo.InvariantCulture)
                })));

    private static HttpClient CreateHttpClient(WebApplicationFactory<Program> apiFactory) =>
        apiFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

    private FileSentryClient CreateSdkClient(HttpClient httpClient) =>
        new(httpClient, new FileSentryClientOptions
        {
            BaseAddress = httpClient.BaseAddress!,
            ApiKey = factory.ServiceApiKey
        });

    private sealed class AlwaysCleanClamAvClient : IClamAvClient
    {
        public Task<bool> PingAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<ClamAvScanResult> ScanAsync(
            Stream content,
            CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[4096];
            while (await content.ReadAsync(buffer, cancellationToken) > 0)
            {
            }

            return ClamAvScanResult.Clean() with
            {
                ScannerVersion = "ClamAV SDK integration fake"
            };
        }
    }
}
