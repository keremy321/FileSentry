using System.Diagnostics;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Thousands of entries and records: the circuit breaker must count exactly without acting,
// and the bounded oldest-first selection must act on exactly MaximumActionsPerPass items.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageMaintenanceScaleTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int RecordCount = 2000;
    private const int QuarantineOrphanCount = 2500;
    private const int CleanOrphanCount = 1000;
    private const int TempCount = 2000;
    private static readonly TimeSpan MaximumRunDuration = TimeSpan.FromSeconds(30);

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Fact]
    public async Task LargeDataset_CircuitBreakerCountsExactly_AndBoundedSelectionActsOldestFirst()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        Guid[] recordIds = NewIds(RecordCount);
        await InsertRecordsAsync(ownerId, recordIds);
        // Lowercase hex order is PostgreSQL's uuid order. Bytes are missing for the first and
        // last record of the keyset and for records spread across every 500-row page, so an
        // exact MissingBytes count proves that paging inspected every record exactly once.
        Guid[] keysetOrder = [.. recordIds.OrderBy(id => id.ToString("N"), StringComparer.Ordinal)];
        HashSet<Guid> missing = [.. keysetOrder.Where((_, index) => index % 97 == 0), keysetOrder[^1]];
        foreach (Guid recordId in recordIds.Where(id => !missing.Contains(id)))
        {
            WriteFile(_context.QuarantinePath(recordId), 1, Old);
        }

        foreach (Guid orphanId in NewIds(QuarantineOrphanCount))
        {
            WriteFile(_context.QuarantinePath(orphanId), 1, Old);
        }

        foreach (Guid orphanId in NewIds(CleanOrphanCount))
        {
            WriteFile(_context.CleanPath(orphanId), 1, Old);
        }

        // Distinct ages: temps[i] is i minutes older than Old, so the highest indexes are oldest.
        string[] temps = new string[TempCount];
        for (int index = 0; index < TempCount; index++)
        {
            temps[index] = WriteFile(_context.NewTempPath(), 1, Old + TimeSpan.FromMinutes(index));
        }

        long chargedBefore = await _context.GetChargedBytesAsync(ownerId);
        Assert.Equal(RecordCount, chargedBefore);

        // Pass 1, default-sized limit: both orphan passes trip the breaker and act on nothing.
        (StorageMaintenanceReport first, TimeSpan firstDuration) = await TimedEnforceAsync(100);

        Assert.InRange(firstDuration, TimeSpan.Zero, MaximumRunDuration);
        Assert.Equal(2, first.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(QuarantineOrphanCount + CleanOrphanCount, first.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(0, first.Resolved(StorageFinding.OrphanedFile));
        Assert.Equal(RecordCount - missing.Count + QuarantineOrphanCount, Directory.GetFiles(factory.QuarantineRootPath).Length);
        Assert.Equal(CleanOrphanCount, Directory.GetFiles(factory.CleanRootPath).Length);
        Assert.Equal(missing.Count, first.Detected(StorageFinding.MissingBytes));
        Assert.Equal(0, first.Detected(StorageFinding.UnexpectedEntry));
        Assert.Equal(TempCount, first.Detected(StorageFinding.ExpiredTempFile));
        Assert.Equal(100, first.Resolved(StorageFinding.ExpiredTempFile));
        AssertTempsRemaining(temps, TempCount - 100);

        // Pass 2, raised limit: clean (1000 candidates, at the limit) acts; quarantine still
        // exceeds it and acts on nothing; temp removes exactly the next 1000 oldest.
        (StorageMaintenanceReport second, TimeSpan secondDuration) = await TimedEnforceAsync(1000);

        Assert.InRange(secondDuration, TimeSpan.Zero, MaximumRunDuration);
        Assert.Equal(1, second.Detected(StorageFinding.CircuitOpen));
        Assert.Equal(QuarantineOrphanCount + CleanOrphanCount, second.Detected(StorageFinding.OrphanedFile));
        Assert.Equal(CleanOrphanCount, second.Resolved(StorageFinding.OrphanedFile));
        Assert.Empty(Directory.GetFiles(factory.CleanRootPath));
        Assert.Equal(RecordCount - missing.Count + QuarantineOrphanCount, Directory.GetFiles(factory.QuarantineRootPath).Length);
        Assert.Equal(missing.Count, second.Detected(StorageFinding.MissingBytes));
        Assert.Equal(1000, second.Resolved(StorageFinding.ExpiredTempFile));
        AssertTempsRemaining(temps, TempCount - 1100);
        Assert.Equal(CleanOrphanCount, (await _context.LoadAuditsAsync()).Count);

        Assert.Equal(chargedBefore, await _context.GetChargedBytesAsync(ownerId));
        Assert.Equal(RecordCount, await CountRecordsAsync());
    }

    private async Task<(StorageMaintenanceReport Report, TimeSpan Duration)> TimedEnforceAsync(int limit)
    {
        var stopwatch = Stopwatch.StartNew();
        StorageMaintenanceReport report = await _context.EnforceAsync(options =>
            options.MaximumActionsPerPass = limit);
        return (report, stopwatch.Elapsed);
    }

    // Exactly the newest `remaining` temp files are left: removal was strictly oldest first.
    private static void AssertTempsRemaining(string[] temps, int remaining)
    {
        for (int index = 0; index < temps.Length; index++)
        {
            Assert.True(
                File.Exists(temps[index]) == index < remaining,
                $"Temp file {index} should {(index < remaining ? "remain" : "be removed")}.");
        }
    }

    private async Task InsertRecordsAsync(Guid ownerId, Guid[] recordIds)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
        string suffix = StoragePathProvider.StorageNameSuffix;
        await dbContext.Database.ExecuteSqlAsync($"""
            INSERT INTO "FileRecords" (
                "Id", "OwnerId", "OriginalFileName", "StorageName", "StorageState", "SizeBytes",
                "Sha256", "DetectedMediaType", "Status", "ScanAttemptCount", "CreatedAtUtc",
                "UpdatedAtUtc")
            SELECT id, {ownerId}, 'scale.pdf', replace(id::text, '-', '') || {suffix},
                   'Quarantine', 1, repeat('a', 64), 'application/pdf', 'PendingScan', 0,
                   now(), now()
            FROM unnest({recordIds}) AS id
            """);
    }

    private async Task<int> CountRecordsAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileSentryDbContext>().FileRecords.CountAsync();
    }

    private static Guid[] NewIds(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
}
