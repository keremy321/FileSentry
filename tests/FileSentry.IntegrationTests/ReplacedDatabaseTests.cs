using System.Data.Common;
using System.Security.Cryptography;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.IntegrationTests;

// The database is replaced in the middle of one operation: after it read its record, and before it changes
// anything. The regular check of the lock does not run in these tests, so only the comparison of the operation
// itself can notice it. The new database lists the same file, so nothing else stops the operation.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ReplacedDatabaseTests(AuthenticationApiFactory factory) : StorageInstallationTests(factory)
{
    private const int RetentionDays = 30;

    [Fact]
    public async Task OwnerDelete_KeepsTheFile()
    {
        var replacement = new ActionAfterQuery("FOR UPDATE", () => ReplaceDatabaseAsync());
        await using WebApplicationFactory<Program> host = CreateHost(replacement);
        FileRecord record = await InsertAsync(FileStorageState.Clean);

        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            var exception = await Assert.ThrowsAsync<FileAccessException>(() => scope.ServiceProvider
                .GetRequiredService<FileAccessService>()
                .DeleteAsync(record.OwnerId, record.Id, "correlation", default));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, exception.StatusCode);
            Assert.Equal(StorageIdentityGate.ErrorCode, exception.Code);
        }

        Assert.Equal(1, replacement.Runs);
        await AssertUnchangedAsync(record);
    }

    [Fact]
    public async Task InfectedFile_IsNotRemoved()
    {
        var replacement = new ActionAfterQuery("FOR UPDATE", () => ReplaceDatabaseAsync());
        await using WebApplicationFactory<Program> host = CreateHost(replacement);
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Infected);

        await FinishScansAsync(host);

        Assert.Equal(1, replacement.Runs);
        Assert.True(File.Exists(PathOf(record)));
        FileRecord stored = await ReadAsync();
        Assert.Equal(FileRecordStatus.Infected, stored.Status);
        Assert.Equal(FileStorageState.Quarantine, stored.StorageState);
    }

    [Fact]
    public async Task Promotion_DoesNotBegin()
    {
        var replacement = new ActionAfterQuery("FOR UPDATE", () => ReplaceDatabaseAsync());
        await using WebApplicationFactory<Program> host = CreateHost(replacement);
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Clean);
        var steps = new List<StoredFilePromotionStep>();

        await FinishScansAsync(host, steps.Add);

        Assert.Equal(1, replacement.Runs);
        Assert.Empty(steps);
        await AssertPromotionWaitsAsync(record);
    }

    [Fact]
    public async Task Promotion_KeepsTheOriginal()
    {
        await using WebApplicationFactory<Program> host = CreateHost(after: null);
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Clean);
        var steps = new List<StoredFilePromotionStep>();

        await FinishScansAsync(host, step =>
        {
            steps.Add(step);
            if (step == StoredFilePromotionStep.OriginalUnneeded)
            {
                ReplaceDatabaseAsync().GetAwaiter().GetResult();
            }
        });

        Assert.Equal(StoredFilePromotionStep.OriginalUnneeded, steps[^1]);
        await AssertPromotionWaitsAsync(record);
    }

    // A failure without a known cause ends the attempt. In another database it says nothing about the file.
    [Fact]
    public async Task FailedPromotion_IsNoResult()
    {
        await using WebApplicationFactory<Program> host = CreateHost(after: null);
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Clean);

        await FinishScansAsync(host, step =>
        {
            if (step == StoredFilePromotionStep.Starting)
            {
                ReplaceDatabaseAsync().GetAwaiter().GetResult();
                throw new IOException("The file has other content.");
            }
        });

        await AssertPromotionWaitsAsync(record);
    }

    [Fact]
    public async Task FailedScanRetention_KeepsTheFile_AndTheRunIsNotComplete()
    {
        var replacement = new ActionAfterQuery("\"ScanCompletedAtUtc\" <= ", "FOR UPDATE", () => ReplaceDatabaseAsync());
        await using WebApplicationFactory<Program> host = CreateHost(replacement);
        FileRecord record = await InsertAsync(FileStorageState.Quarantine, stored =>
        {
            stored.Status = FileRecordStatus.ScanFailed;
            stored.ScanCompletedAtUtc = DateTimeOffset.UtcNow.AddDays(-2 * RetentionDays);
        });

        StorageMaintenanceReport report = await RunMaintenanceAsync(host, RetentionDays);

        Assert.Equal(1, replacement.Runs);
        Assert.Equal(1, report.Detected(StorageFinding.ExpiredFailedScan));
        Assert.Equal(StorageMaintenanceOutcome.Incomplete, report.Outcome);
        Assert.Equal(0, report.TotalResolved);
        await AssertUnchangedAsync(record);
    }

    // The last pass of a run, so no later check can notice it instead.
    [Fact]
    public async Task Purge_KeepsTheRecord_AndTheRunIsNotComplete()
    {
        var replacement = new ActionAfterQuery("FOR UPDATE OF f", () => ReplaceDatabaseAsync());
        await using WebApplicationFactory<Program> host = CreateHost(replacement);
        await InsertAsync(FileStorageState.Deleted, stored =>
        {
            stored.Status = FileRecordStatus.Deleted;
            stored.UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-2 * RetentionDays);
        });

        StorageMaintenanceReport report = await RunMaintenanceAsync(host, RetentionDays);

        Assert.Equal(1, replacement.Runs);
        Assert.Equal(1, report.Detected(StorageFinding.ExpiredDeletedRecord));
        Assert.Equal(0, report.TotalResolved);
        Assert.Equal(FileRecordStatus.Deleted, (await ReadAsync()).Status);
        Assert.Equal(StorageMaintenanceOutcome.Incomplete, report.Outcome);
    }

    // The regular check read the old ID before the replacement and stores its result only now, between the
    // query of the run and its answer.
    [Fact]
    public async Task LateResultOfAnotherCheck_DoesNotChangeTheAnswer()
    {
        await using WebApplicationFactory<Program> host =
            StorageMaintenanceTestContext.WithControlledGate(CreateHost(after: null), out Func<ControlledStorageGate> gate);
        _ = host.Services;
        StorageInstallation original = await ReadInstallationAsync();
        string orphan = Path.Combine(RootPath, "clean", $"{Guid.NewGuid():N}.quarantine");
        WriteOldFile(orphan);
        gate().BeforeCheck = () => gate().Reopen(original);
        await ReplaceDatabaseAsync();

        StorageMaintenanceReport report = await RunMaintenanceAsync(host);

        Assert.Equal(StorageMaintenanceOutcome.Skipped, report.Outcome);
        Assert.True(File.Exists(orphan));
    }

    // Another operation can have read the old ID before the replacement too. Its late result must not open
    // the gate for all others.
    [Fact]
    public async Task OnlyTheRegularCheck_OpensTheGateAgain()
    {
        await using WebApplicationFactory<Program> host = CreateHost(after: null);
        var gate = host.Services.GetRequiredService<StorageIdentityGate>();
        StorageInstallation original = await ReadInstallationAsync();
        await using FileSentryDbContext dbContext = OpenDatabase();
        await ReplaceDatabaseAsync();
        Assert.False(await gate.IsVerifiedAsync(dbContext, default));
        await ExecuteAsync($"""UPDATE "StorageIdentities" SET "InstallationId" = '{original.Id}'""");

        Assert.False(await gate.IsVerifiedAsync(dbContext, default));
        Assert.False(gate.IsVerified());

        gate.Reopen(original);
        Assert.True(await gate.IsVerifiedAsync(dbContext, default));
    }

    private WebApplicationFactory<Program> CreateHost(ActionAfterQuery? after)
    {
        WebApplicationFactory<Program> host = CreateHost(time: new WithoutLockChecks());
        if (after is not null)
        {
            host = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FileSentryDbContext>(options => options.AddInterceptors(after))));
        }

        _ = host.Services;
        return host;
    }

    private async Task<StorageInstallation> ReadInstallationAsync()
    {
        StorageIdentity identity = await ReadIdentityAsync();
        return new StorageInstallation(identity.InstallationId, identity.MarkersCreatedAtUtc!.Value);
    }

    private string PathOf(FileRecord record) => Path.Combine(
        RootPath, record.StorageState == FileStorageState.Clean ? "clean" : "quarantine", record.StorageName);

    private async Task<FileRecord> InsertAsync(
        FileStorageState state,
        Action<FileRecord>? change = null,
        ScanAttemptResult? result = null)
    {
        await InsertRecordsAsync(state, count: 1);
        await using FileSentryDbContext dbContext = OpenDatabase();
        FileRecord record = await dbContext.FileRecords.SingleAsync();
        record.Sha256 = Convert.ToHexStringLower(SHA256.HashData("stored"u8));
        change?.Invoke(record);
        if (result is not null)
        {
            dbContext.ScanAttempts.Add(new ScanAttempt
            {
                Id = record.ActiveScanAttemptId!.Value,
                FileRecordId = record.Id,
                AttemptNumber = 1,
                StartedAtUtc = record.CreatedAtUtc,
                CompletedAtUtc = record.CreatedAtUtc,
                Result = result.Value
            });
        }

        await dbContext.SaveChangesAsync();
        if (state != FileStorageState.Deleted)
        {
            WriteOldFile(PathOf(record));
        }

        // As the database stores it.
        return await ReadAsync();
    }

    // Its result is stored, and the worker still has to act on it.
    private Task<FileRecord> InsertScannedAsync(ScanAttemptResult result) => InsertAsync(
        FileStorageState.Quarantine,
        record =>
        {
            record.Status = FileRecordStatus.Scanning;
            record.ScanAttemptCount = 1;
            record.ScanningStartedAtUtc = record.CreatedAtUtc;
            record.ActiveScanAttemptId = Guid.NewGuid();
        },
        result);

    private static async Task FinishScansAsync(
        WebApplicationFactory<Program> host,
        Action<StoredFilePromotionStep>? observe = null)
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var workflow = ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
            scope.ServiceProvider,
            (StoredFilePromotionObserver)(step => observe?.Invoke(step)));
        await workflow.PrepareDurableWorkAsync(default);
    }

    private async Task<FileRecord> ReadAsync()
    {
        await using FileSentryDbContext dbContext = OpenDatabase();
        return await dbContext.FileRecords.AsNoTracking().SingleAsync();
    }

    private async Task AssertUnchangedAsync(FileRecord record)
    {
        Assert.True(File.Exists(PathOf(record)));
        FileRecord stored = await ReadAsync();
        Assert.Equal(record.Status, stored.Status);
        Assert.Equal(record.StorageState, stored.StorageState);
        Assert.Equal(record.UpdatedAtUtc, stored.UpdatedAtUtc);
    }

    private async Task AssertPromotionWaitsAsync(FileRecord record)
    {
        Assert.True(File.Exists(PathOf(record)));
        FileRecord stored = await ReadAsync();
        Assert.Equal(FileRecordStatus.Scanning, stored.Status);
        Assert.Equal(FileStorageState.Quarantine, stored.StorageState);
        Assert.Equal(1, stored.ScanAttemptCount);
        Assert.NotNull(stored.NextScanAttemptAtUtc);
    }

    // The lock keeps its connection, but does not look at the database again.
    private sealed class WithoutLockChecks : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(
                callback,
                state,
                dueTime == TimeSpan.FromSeconds(10) ? Timeout.InfiniteTimeSpan : dueTime,
                period);
    }

    // Runs once, after the first query with this text was answered and before its caller continues.
    private sealed class ActionAfterQuery(string text, string secondText, Func<Task> action) : DbCommandInterceptor
    {
        public ActionAfterQuery(string text, Func<Task> action)
            : this(text, text, action)
        {
        }

        public int Runs { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Runs == 0
                && command.CommandText.Contains(text, StringComparison.Ordinal)
                && command.CommandText.Contains(secondText, StringComparison.Ordinal))
            {
                Runs++;
                await action();
            }

            return result;
        }
    }
}
