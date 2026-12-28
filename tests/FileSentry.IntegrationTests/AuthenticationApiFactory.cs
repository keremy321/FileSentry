using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;

namespace FileSentry.IntegrationTests;

public sealed class AuthenticationApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private static readonly byte[] ExpectedClamAvPing = Encoding.ASCII.GetBytes("zPING\0");
    private static readonly byte[] ClamAvPong = Encoding.ASCII.GetBytes("PONG\0");

    private readonly PostgreSqlContainer _postgreSqlContainer = new PostgreSqlBuilder(TestContainerImages.PostgreSql)
        .WithImagePullPolicy(TestContainerImages.PullPolicy)
        .WithDatabase("filesentry_tests")
        .WithUsername("filesentry_tests")
        .WithPassword($"test-{Guid.NewGuid():N}")
        .Build();
    private readonly TcpListener _clamAvListener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _clamAvCancellationSource = new();
    private readonly CollectingLoggerProvider _logProvider = new();
    private readonly string _storageRootPath = Path.Combine(
        Path.GetTempPath(),
        $"filesentry-integration-{Guid.NewGuid():N}");
    private Task? _clamAvServerTask;

    public AuthenticationApiFactory()
    {
        SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        ServiceApiKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    }

    public string Issuer { get; } = "FileSentry.IntegrationTests";

    public string Audience { get; } = "FileSentry.IntegrationTests.Client";

    public string SigningKey { get; }

    public Guid ServiceId { get; } = Guid.NewGuid();

    public string ServiceName { get; } = "integration-client";

    public string ServiceApiKey { get; }

    public IReadOnlyCollection<string> LogMessages => _logProvider.Messages;

    public IReadOnlyCollection<(string Category, Exception Exception)> LoggedExceptions =>
        _logProvider.Exceptions;

    public string StorageRootPath => _storageRootPath;

    public string TempRootPath => Path.Combine(_storageRootPath, "temp");

    public string QuarantineRootPath => Path.Combine(_storageRootPath, "quarantine");

    public string CleanRootPath => Path.Combine(_storageRootPath, "clean");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(logging => logging.AddProvider(_logProvider));
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PostgreSql"] = _postgreSqlContainer.GetConnectionString(),
                ["ClamAV:Host"] = IPAddress.Loopback.ToString(),
                ["ClamAV:Port"] = GetClamAvPort().ToString(),
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:AccessTokenLifetimeMinutes"] = "15",
                ["ServiceAuthentication:Enabled"] = "true",
                ["ServiceAuthentication:ServiceId"] = ServiceId.ToString(),
                ["ServiceAuthentication:ServiceName"] = ServiceName,
                ["ServiceAuthentication:ApiKey"] = ServiceApiKey,
                ["AuthenticationRateLimit:PermitLimit"] = "1000",
                ["AuthenticationRateLimit:WindowSeconds"] = "60",
                ["UploadRateLimit:PermitLimit"] = "1000",
                ["UploadRateLimit:WindowSeconds"] = "60",
                ["ScannerWorker:Enabled"] = "false",
                ["StorageMaintenance:Enabled"] = "false",
                ["Storage:RootPath"] = _storageRootPath
            });
        });
    }

    async Task IAsyncLifetime.InitializeAsync()
    {
        await _postgreSqlContainer.StartAsync();
        _clamAvListener.Start();
        _clamAvServerTask = RunClamAvServerAsync(_clamAvCancellationSource.Token);

        // Before the first host starts, as in a deployment. The API needs the storage identity.
        DbContextOptions<FileSentryDbContext> options = new DbContextOptionsBuilder<FileSentryDbContext>()
            .UseNpgsql(_postgreSqlContainer.GetConnectionString())
            .Options;
        await using (var dbContext = new FileSentryDbContext(options))
        {
            await dbContext.Database.MigrateAsync();
        }

        using IServiceScope scope = Services.CreateScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<ServiceIdentityProvisioner>();
        await provisioner.EnsureProvisionedAsync(default);
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _clamAvCancellationSource.CancelAsync();
        _clamAvListener.Stop();

        if (_clamAvServerTask is not null)
        {
            try
            {
                await _clamAvServerTask;
            }
            catch (OperationCanceledException) when (_clamAvCancellationSource.IsCancellationRequested)
            {
            }
        }

        _clamAvCancellationSource.Dispose();
        await _postgreSqlContainer.DisposeAsync();

        if (Directory.Exists(_storageRootPath))
        {
            Directory.Delete(_storageRootPath, recursive: true);
        }
    }

    private int GetClamAvPort()
    {
        if (_clamAvListener.LocalEndpoint is not IPEndPoint endpoint)
        {
            _clamAvListener.Start();
            endpoint = (IPEndPoint)_clamAvListener.LocalEndpoint;
        }

        return endpoint.Port;
    }

    private async Task RunClamAvServerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using TcpClient client = await _clamAvListener.AcceptTcpClientAsync(cancellationToken);
            await using NetworkStream stream = client.GetStream();
            try
            {
                byte[] command = new byte[ExpectedClamAvPing.Length];
                await stream.ReadExactlyAsync(command, cancellationToken);

                if (command.AsSpan().SequenceEqual(ExpectedClamAvPing))
                {
                    await stream.WriteAsync(ClamAvPong, cancellationToken);
                }
                else if (command.AsSpan().SequenceEqual("zINSTR"u8))
                {
                    await AnswerSelfTestAsync(stream, cancellationToken);
                }
            }
            catch (IOException)
            {
                // The client went away.
            }
        }
    }

    // Before a scanned file becomes Clean, the API checks this scanner. Its contents arrive in one chunk.
    private static async Task AnswerSelfTestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte["EAM\0"u8.Length + sizeof(uint)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        byte[] content = new byte[Math.Min(
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(header.Length - sizeof(uint))),
            1024 * 1024)];
        await stream.ReadExactlyAsync(content, cancellationToken);
        if (ClamAvSelfTestCheck.All.FirstOrDefault(check => check.Content.AsSpan().SequenceEqual(content)) is { } selfTest)
        {
            await stream.ReadExactlyAsync(new byte[sizeof(uint)], cancellationToken);
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(FakeClamd.PassSelfTest(selfTest.Name) + "\0"),
                cancellationToken);
        }
    }
}
