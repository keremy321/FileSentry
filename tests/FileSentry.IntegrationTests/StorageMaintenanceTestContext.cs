using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace FileSentry.IntegrationTests;

// Shared helpers for the storage maintenance suites. Every test starts from ResetAsync, so
// tests in the (non-parallel) collection never observe each other's records or files.
internal sealed class StorageMaintenanceTestContext(AuthenticationApiFactory factory)
{
    public const int MinimumAgeMinutes = 15;

    // Comfortably beyond MinimumAgeMinutes so clock granularity never matters.
    public static readonly TimeSpan Old = TimeSpan.FromHours(2);

    private static readonly TimeSpan ConditionTimeout = TimeSpan.FromSeconds(30);
    private static readonly Lazy<bool> PosixPermissionsEnforced = new(ProbePosixPermissions);

    public AuthenticationApiFactory Factory => factory;

    // Link targets outside the three storage areas. Maintenance never scans the storage
    // root itself, and placing it there keeps it on the same filesystem (for hard links) and
    // lets the factory remove it on disposal.
    public string OutsideRootPath => Path.Combine(factory.StorageRootPath, "outside-link-targets");

    private IEnumerable<string> AreaRoots =>
        [factory.TempRootPath, factory.QuarantineRootPath, factory.CleanRootPath];

    // ---------------------------------------------------------------- reset and snapshots

    public async Task ResetAsync()
    {
        foreach (string root in AreaRoots)
        {
            RestoreDirectoryMode(root);
            EmptyDirectory(root);
        }

        if (Directory.Exists(OutsideRootPath))
        {
            Directory.Delete(OutsideRootPath, recursive: true);
        }

        Directory.CreateDirectory(OutsideRootPath);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        // Scan attempts are removed by the cascade.
        await dbContext.Database.ExecuteSqlRawAsync(
            """DELETE FROM "FileRecords"; DELETE FROM "AuditEvents";""");
    }

    // Everything storage maintenance could change: every entry of every area and the
    // outside directory (without following links), every record, scan attempt, and audit.
    public async Task<string> SnapshotAsync()
    {
        var builder = new StringBuilder();
        foreach (string root in AreaRoots.Append(OutsideRootPath))
        {
            foreach (FileSystemInfo entry in new DirectoryInfo(root)
                         .EnumerateFileSystemInfos()
                         .OrderBy(info => info.Name, StringComparer.Ordinal))
            {
                builder.Append(Path.GetFileName(root)).Append('/').Append(entry.Name)
                    .Append('|').Append(entry.LinkTarget ?? "-")
                    .Append('|').Append(entry is FileInfo file && entry.LinkTarget is null ? file.Length : -1)
                    .Append('|').Append(entry.LastWriteTimeUtc.Ticks)
                    .AppendLine();
            }
        }

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        builder.AppendLine(JsonSerializer.Serialize(await dbContext.FileRecords
            .AsNoTracking().OrderBy(record => record.Id).ToListAsync()));
        builder.AppendLine(JsonSerializer.Serialize(await dbContext.ScanAttempts
            .AsNoTracking().OrderBy(attempt => attempt.Id).ToListAsync()));
        builder.AppendLine(JsonSerializer.Serialize(await dbContext.AuditEvents
            .AsNoTracking().OrderBy(auditEvent => auditEvent.Id).ToListAsync()));
        return builder.ToString();
    }

    // ---------------------------------------------------------------- maintenance runs

    public static StorageMaintenanceOptions CreateOptions(
        StorageMaintenanceMode mode,
        Action<StorageMaintenanceOptions>? configure = null)
    {
        var options = new StorageMaintenanceOptions
        {
            Mode = mode,
            MinimumAgeMinutes = MinimumAgeMinutes
        };
        configure?.Invoke(options);
        ValidateOptionsResult validation =
            new StorageMaintenanceOptionsValidator().Validate(null, options);
        Assert.True(validation.Succeeded, validation.FailureMessage);
        return options;
    }

    // Runs one maintenance pass with explicit options in a scope of the given host. Using a
    // host's own services matters for temp retention: ActiveUploadRegistry is per host, so a
    // different host behaves like another process that only sees file locks.
    public async Task<StorageMaintenanceReport> RunAsync(
        StorageMaintenanceMode mode,
        Action<StorageMaintenanceOptions>? configure = null,
        IServiceProvider? services = null,
        CancellationToken cancellationToken = default)
    {
        StorageMaintenanceOptions options = CreateOptions(mode, configure);
        await using AsyncServiceScope scope = (services ?? factory.Services).CreateAsyncScope();
        var runner = ActivatorUtilities.CreateInstance<StorageMaintenanceRunner>(
            scope.ServiceProvider,
            Options.Create(options));
        StorageMaintenanceReport report = await runner.RunAsync(cancellationToken);
        Assert.Equal(mode, report.Mode);
        return report;
    }

    public Task<StorageMaintenanceReport> EnforceAsync(
        Action<StorageMaintenanceOptions>? configure = null,
        IServiceProvider? services = null) =>
        RunAsync(StorageMaintenanceMode.Enforce, configure, services);

    public Task<StorageMaintenanceReport> ReportAsync(
        Action<StorageMaintenanceOptions>? configure = null,
        IServiceProvider? services = null) =>
        RunAsync(StorageMaintenanceMode.ReportOnly, configure, services);

    public WebApplicationFactory<Program> WithInterceptors(params IInterceptor[] interceptors) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<FileSentryDbContext>(options =>
                options.AddInterceptors(interceptors))));

    // ---------------------------------------------------------------- database helpers

    public async Task<Guid> CreateOwnerAsync()
    {
        Guid ownerId = Guid.NewGuid();
        string email = $"maintenance-{ownerId:N}@example.com";
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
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

    public static FileRecord NewRecord(
        Guid ownerId,
        FileRecordStatus status,
        FileStorageState storageState,
        long sizeBytes = 16,
        DateTimeOffset? timestamp = null)
    {
        Guid fileId = Guid.NewGuid();
        DateTimeOffset at = timestamp ?? DateTimeOffset.UtcNow;
        return new FileRecord
        {
            Id = fileId,
            OwnerId = ownerId,
            OriginalFileName = "maintenance.pdf",
            StorageName = $"{fileId:N}{StoragePathProvider.StorageNameSuffix}",
            StorageState = storageState,
            SizeBytes = sizeBytes,
            // Matches the zero-filled bytes WriteFile creates for the same size.
            Sha256 = Convert.ToHexString(SHA256.HashData(new byte[sizeBytes])).ToLowerInvariant(),
            DetectedMediaType = "application/pdf",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = status,
            CreatedAtUtc = at,
            UpdatedAtUtc = at
        };
    }

    public async Task InsertAsync(params object[] entities)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        dbContext.AddRange(entities);
        await dbContext.SaveChangesAsync();
    }

    // A file that waits for its scan, with its bytes in quarantine.
    public async Task<FileRecord> InsertWaitingAsync(string content)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(content);
        FileRecord record = NewRecord(
            await CreateOwnerAsync(),
            FileRecordStatus.PendingScan,
            FileStorageState.Quarantine,
            bytes.Length);
        record.Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(QuarantinePath(record.Id), bytes);
        await InsertAsync(record);
        return record;
    }

    public async Task<FileRecord?> LoadRecordAsync(Guid fileId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .FileRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(record => record.Id == fileId);
    }

    public async Task<long> GetChargedBytesAsync(Guid ownerId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider
            .GetRequiredService<StorageQuotaService>()
            .GetChargedBytesAsync(ownerId, default);
    }

    public async Task<List<AuditEvent>> LoadAuditsAsync(Guid? fileId = null)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        IQueryable<AuditEvent> query = scope.ServiceProvider
            .GetRequiredService<FileSentryDbContext>()
            .AuditEvents
            .AsNoTracking();
        if (fileId is Guid id)
        {
            query = query.Where(auditEvent => auditEvent.FileRecordId == id);
        }

        return await query.OrderBy(auditEvent => auditEvent.OccurredAtUtc).ToListAsync();
    }

    public async Task<int> CountScanAttemptsAsync(Guid fileId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>()
            .ScanAttempts
            .CountAsync(attempt => attempt.FileRecordId == fileId);
    }

    public async Task<string> GetConnectionStringAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        string connectionString = scope.ServiceProvider
            .GetRequiredService<FileSentryDbContext>()
            .Database
            .GetConnectionString()
            ?? throw new InvalidOperationException("No connection string is configured.");
        // Unpooled, so closing a test session really ends it and releases its locks.
        return new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ToString();
    }

    public async Task<DatabaseSession> OpenSessionAsync() =>
        await DatabaseSession.OpenAsync(await GetConnectionStringAsync());

    // Advisory bigint keys are reported by pg_locks as classid (high) and objid (low) with
    // objsubid 1.
    public async Task<long> CountAdvisoryLocksAsync(long key, bool? granted = null)
    {
        ulong unsignedKey = unchecked((ulong)key);
        long classId = (long)(unsignedKey >> 32);
        long objectId = (long)(unsignedKey & 0xFFFFFFFF);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        List<bool> locks = await dbContext.Database
            .SqlQuery<bool>($"""
                SELECT granted AS "Value"
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND classid::bigint = {classId}
                  AND objid::bigint = {objectId}
                  AND objsubid = 1
                """)
            .ToListAsync();
        return locks.Count(isGranted => granted is null || isGranted == granted);
    }

    // Terminates the backend that holds an advisory lock, like a crashed or partitioned
    // database connection, and waits until PostgreSQL has released its locks.
    public async Task TerminateLockHolderAsync(long key)
    {
        ulong unsignedKey = unchecked((ulong)key);
        long classId = (long)(unsignedKey >> 32);
        long objectId = (long)(unsignedKey & 0xFFFFFFFF);
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            int pid = await dbContext.Database
                .SqlQuery<int>($"""
                    SELECT pid AS "Value"
                    FROM pg_locks
                    WHERE locktype = 'advisory' AND granted
                      AND classid::bigint = {classId}
                      AND objid::bigint = {objectId}
                      AND objsubid = 1
                    """)
                .SingleAsync();
            Assert.True(await dbContext.Database
                .SqlQuery<bool>($"SELECT pg_terminate_backend({pid}) AS \"Value\"")
                .SingleAsync());
        }

        using var timeout = new CancellationTokenSource(ConditionTimeout);
        while (await CountAdvisoryLocksAsync(key) > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    public async Task WaitForAdvisoryLockAsync(long key, bool granted)
    {
        using var timeout = new CancellationTokenSource(ConditionTimeout);
        while (await CountAdvisoryLocksAsync(key, granted) == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    // Waits until some session waits for a row lock (a tuple or transaction-id lock) that it
    // has not been granted, i.e. a blocking FOR UPDATE is queued behind another transaction.
    public async Task WaitForRowLockWaiterAsync()
    {
        using var timeout = new CancellationTokenSource(ConditionTimeout);
        while (true)
        {
            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
                long waiters = await dbContext.Database
                    .SqlQuery<long>($"""
                        SELECT count(*) AS "Value"
                        FROM pg_locks
                        WHERE NOT granted AND locktype IN ('transactionid', 'tuple')
                        """)
                    .SingleAsync(timeout.Token);
                if (waiters > 0)
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    // Quota invariant after Enforce: every old, valid, regular quarantine or clean file that
    // is not explicitly excused belongs to a record that is still charged.
    public async Task AssertNoUnchargedRetainedBytesAsync(params Guid[] excused)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        DateTime cutoff = DateTime.UtcNow.AddMinutes(-MinimumAgeMinutes);
        foreach (string root in new[] { factory.QuarantineRootPath, factory.CleanRootPath })
        {
            foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles())
            {
                if (file.LinkTarget is not null
                    || file.LastWriteTimeUtc > cutoff
                    || !StoragePathProvider.TryParseStorageName(file.Name, out Guid fileId)
                    || excused.Contains(fileId))
                {
                    continue;
                }

                bool charged = await dbContext.FileRecords.AnyAsync(record =>
                    record.StorageName == file.Name
                    && record.StorageState != FileStorageState.Deleted);
                Assert.True(charged, $"Uncharged retained bytes for {fileId} after Enforce.");
            }
        }
    }

    // ---------------------------------------------------------------- filesystem helpers

    public string QuarantinePath(Guid fileId) =>
        Path.Combine(factory.QuarantineRootPath, $"{fileId:N}{StoragePathProvider.StorageNameSuffix}");

    public string CleanPath(Guid fileId) =>
        Path.Combine(factory.CleanRootPath, $"{fileId:N}{StoragePathProvider.StorageNameSuffix}");

    public string PromotionPath(Guid fileId) => CleanPath(fileId) + StoragePathProvider.PromotionNameSuffix;

    public string NewTempPath() =>
        Path.Combine(factory.TempRootPath, $"{Guid.NewGuid():N}{StoragePathProvider.TempNameSuffix}");

    public static string WriteFile(string path, long length, TimeSpan? age = null)
    {
        File.WriteAllBytes(path, new byte[length]);
        if (age is TimeSpan fileAge)
        {
            SetAge(path, fileAge);
        }

        return path;
    }

    public static void SetAge(string path, TimeSpan age) =>
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);

    public static HashSet<string> ListNames(string root) =>
        new DirectoryInfo(root)
            .EnumerateFileSystemInfos()
            .Select(info => info.Name)
            .Where(name => name != StorageMarker.FileName)
            .ToHashSet(StringComparer.Ordinal);

    // The full paths of all files except the marker of the storage identity.
    public static string[] StoredFiles(string root) =>
        [.. Directory.GetFiles(root).Where(path => Path.GetFileName(path) != StorageMarker.FileName)];

    // The same with directories and links.
    public static string[] StoredEntries(string root) =>
        [.. Directory.GetFileSystemEntries(root).Where(path => Path.GetFileName(path) != StorageMarker.FileName)];

    // A host whose storage gate the test controls. The gate exists once the host has started.
    public static WebApplicationFactory<Program> WithControlledGate(
        WebApplicationFactory<Program> factory,
        out Func<ControlledStorageGate> gate)
    {
        WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<StorageIdentityGate, ControlledStorageGate>()));
        gate = () => (ControlledStorageGate)host.Services.GetRequiredService<StorageIdentityGate>();
        return host;
    }

    // Gives another storage root the markers of the test installation, because all hosts of a test
    // class share one database.
    public static void MarkStorage(AuthenticationApiFactory factory, string root)
    {
        foreach (string area in new[] { factory.TempRootPath, factory.QuarantineRootPath, factory.CleanRootPath })
        {
            string directory = Path.Combine(root, Path.GetFileName(area));
            Directory.CreateDirectory(directory);
            string marker = Path.Combine(directory, StorageMarker.FileName);
            if (!File.Exists(marker))
            {
                File.Copy(Path.Combine(area, StorageMarker.FileName), marker);
            }
        }
    }

    // Linux only: the number of descriptors of this process that refer to the path, which
    // distinguishes "writer and lease open" from "only the lease open".
    public static int CountOpenHandles(string path)
    {
        int count = 0;
        foreach (string descriptor in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(descriptor).LinkTarget == path)
                {
                    count++;
                }
            }
            catch (IOException)
            {
                // The descriptor was closed while enumerating.
            }
        }

        return count;
    }

    public static async Task WaitUntilAsync(
        Func<bool> condition,
        string description,
        Func<string>? diagnostics = null)
    {
        using var timeout = new CancellationTokenSource(ConditionTimeout);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out waiting until {description}. {diagnostics?.Invoke()}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    public static bool CanEnforcePosixPermissions() => PosixPermissionsEnforced.Value;

    public static void SetDirectoryMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("POSIX permissions are not available.");
        }

        File.SetUnixFileMode(path, mode);
    }

    public static void RestoreDirectoryMode(string path)
    {
        if (!OperatingSystem.IsWindows() && Directory.Exists(path))
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int link(string oldPath, string newPath);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int mkfifo(string path, uint mode);

    public static void CreateFifo(string path)
    {
        if (mkfifo(path, 0x180) != 0)
        {
            throw new IOException($"mkfifo failed with errno {Marshal.GetLastPInvokeError()}.");
        }
    }

    public static void CreateHardLink(string target, string linkPath)
    {
        if (link(target, linkPath) != 0)
        {
            throw new IOException($"link failed with errno {Marshal.GetLastPInvokeError()}.");
        }
    }

    // ---------------------------------------------------------------- HTTP helpers

    public HttpClient CreateClient(WebApplicationFactory<Program>? host = null) =>
        (host ?? factory).CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            // The redirect handler buffers request bodies so it can resend them, which would
            // defeat GatedContent's streaming pause.
            AllowAutoRedirect = false
        });

    public string CreateToken(Guid ownerId)
    {
        var token = new JwtSecurityToken(
            factory.Issuer,
            factory.Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, ownerId.ToString())],
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(factory.SigningKey)),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        Guid ownerId,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(ownerId));
        HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    public Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid ownerId, byte[] pdf)
    {
        MultipartBody body = MultipartBody.Create(pdf);
        return SendAsync(client, HttpMethod.Post, "/api/v1/files", ownerId, body.ToContent());
    }

    public static async Task<string> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return problem.RootElement.GetProperty("code").GetString() ?? string.Empty;
    }

    // Produces a structurally valid PDF of exactly the requested size.
    public static byte[] SizedPdf(int sizeBytes)
    {
        byte[] header = "%PDF-1.4\n"u8.ToArray();
        byte[] trailer = "\n%%EOF\n"u8.ToArray();
        byte[] content = new byte[sizeBytes];
        content.AsSpan().Fill((byte)' ');
        header.CopyTo(content, 0);
        trailer.CopyTo(content, sizeBytes - trailer.Length);
        return content;
    }

    public void AssertLogsContainNo(params string[] forbidden)
    {
        IReadOnlyCollection<string> messages = factory.LogMessages;
        foreach (string value in forbidden.Append(factory.StorageRootPath))
        {
            Assert.DoesNotContain(messages, message =>
                message.Contains(value, StringComparison.Ordinal));
        }
    }

    // ---------------------------------------------------------------- private helpers

    private static void EmptyDirectory(string root)
    {
        foreach (FileSystemInfo entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry.Name == StorageMarker.FileName)
            {
                continue;
            }

            if (entry is DirectoryInfo directory && entry.LinkTarget is null)
            {
                RestoreDirectoryMode(directory.FullName);
                directory.Delete(recursive: true);
            }
            else if (entry is DirectoryInfo linkToDirectory)
            {
                // Removes the link itself, never the target.
                linkToDirectory.Delete();
            }
            else
            {
                entry.Delete();
            }
        }
    }

    private static bool ProbePosixPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        string probe = Path.Combine(Path.GetTempPath(), $"filesentry-permission-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(probe);
        File.WriteAllBytes(Path.Combine(probe, "entry"), [1]);
        try
        {
            File.SetUnixFileMode(probe, UnixFileMode.None);
            try
            {
                _ = Directory.GetFileSystemEntries(probe);
                // Listing succeeded despite mode 000: running privileged (root or
                // CAP_DAC_OVERRIDE), so permission scenarios cannot be produced.
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }
        finally
        {
            RestoreDirectoryMode(probe);
            Directory.Delete(probe, recursive: true);
        }
    }
}

// Each reading of the elapsed time takes the given step, so a run reaches its time limit after an exact
// number of steps and not after a real time.
internal sealed class SteppingClock : TimeProvider
{
    private long _timestamp;

    public TimeSpan Step { get; set; }

    public TimeSpan Offset { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Add(ref _timestamp, Step.Ticks);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

// A dedicated, unpooled PostgreSQL session for holding locks the way another process would.
internal sealed class DatabaseSession : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private NpgsqlTransaction? _transaction;

    private DatabaseSession(NpgsqlConnection connection) => _connection = connection;

    public static async Task<DatabaseSession> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return new DatabaseSession(connection);
    }

    public async Task BeginAsync() =>
        _transaction = await _connection.BeginTransactionAsync();

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = CreateCommand(sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = CreateCommand(sql, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    // Runs a batch in this session and returns the value of its last statement as text.
    public async Task<string> LastValueAsync(NpgsqlBatch batch)
    {
        batch.Connection = _connection;
        batch.Transaction = _transaction;
        await using NpgsqlDataReader reader = await batch.ExecuteReaderAsync();
        string value = string.Empty;
        do
        {
            while (await reader.ReadAsync())
            {
                // The driver returns null for a function without a result.
                value = reader.GetValue(0)?.ToString() ?? string.Empty;
            }
        }
        while (await reader.NextResultAsync());

        return value;
    }

    // Starts a statement that may block (for example waiting for a lock) without awaiting it.
    public Task ExecuteInBackground(string sql, params (string Name, object Value)[] parameters) =>
        Task.Run(() => ExecuteAsync(sql, parameters));

    private NpgsqlCommand CreateCommand(string sql, (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, _connection, _transaction);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    public async Task RollbackAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }
    }

    public async Task CommitAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await RollbackAsync();
        await _connection.DisposeAsync();
    }
}

// A multipart upload body with known offsets, optionally followed by a small non-file form
// field. Holding the body inside that trailing field pauses the upload after the file has
// been streamed and the temp writer closed, but before format validation starts.
internal sealed class MultipartBody
{
    private const string Boundary = "filesentry-maintenance-boundary";

    private MultipartBody(byte[] bytes, int fileStart, int trailingFieldValueStart)
    {
        Bytes = bytes;
        FileStart = fileStart;
        TrailingFieldValueStart = trailingFieldValueStart;
    }

    public byte[] Bytes { get; }

    public int FileStart { get; }

    // Offset of the trailing field's value, or -1 when there is no trailing field.
    public int TrailingFieldValueStart { get; }

    public static string ContentType => $"multipart/form-data; boundary={Boundary}";

    public static MultipartBody Create(byte[] file, bool withTrailingField = false)
    {
        using var stream = new MemoryStream();
        Write(stream, $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"maintenance.pdf\"\r\nContent-Type: application/pdf\r\n\r\n");
        int fileStart = (int)stream.Length;
        stream.Write(file);
        int trailingStart = -1;
        if (withTrailingField)
        {
            Write(stream, $"\r\n--{Boundary}\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\n");
            trailingStart = (int)stream.Length;
            Write(stream, "trailing-field");
        }

        Write(stream, $"\r\n--{Boundary}--\r\n");
        return new MultipartBody(stream.ToArray(), fileStart, trailingStart);
    }

    public HttpContent ToContent()
    {
        var content = new ByteArrayContent(Bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(ContentType);
        return content;
    }

    public GatedContent ToGatedContent(int gateOffset) => new(Bytes, gateOffset);

    private static void Write(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));
}

// Sends the first gateOffset bytes, then holds the rest of the request body until released.
internal sealed class GatedContent : HttpContent
{
    private readonly byte[] _bytes;
    private readonly int _gateOffset;
    private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GatedContent(byte[] bytes, int gateOffset)
    {
        _bytes = bytes;
        _gateOffset = gateOffset;
        Headers.ContentType = MediaTypeHeaderValue.Parse(MultipartBody.ContentType);
    }

    public Task Sent => _sent.Task;

    public void Release() => _released.TrySetResult();

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(_bytes.AsMemory(0, _gateOffset));
        await stream.FlushAsync();
        _sent.TrySetResult();
        await _released.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await stream.WriteAsync(_bytes.AsMemory(_gateOffset));
        await stream.FlushAsync();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

// The real gate, plus a callback directly after each check: what it changes is noticed only by the next one.
// Bypassed, it stands for the moment between a check and the next access, so a test still reaches the code
// behind the gate with storage that is wrong.
internal sealed class ControlledStorageGate(
    StoragePathProvider storagePaths,
    RepeatedWarningFilter warningFilter,
    ILogger<StorageIdentityGate> logger)
    : StorageIdentityGate(storagePaths, warningFilter, logger)
{
    public Action? BeforeCheck { get; set; }

    public Action? AfterCheck { get; set; }

    public bool IsBypassed { get; set; }

    public int Checks { get; set; }

    public override bool IsVerified()
    {
        if (IsBypassed)
        {
            return true;
        }

        Checks++;
        BeforeCheck?.Invoke();
        bool isVerified = base.IsVerified();
        AfterCheck?.Invoke();
        return isVerified;
    }
}
