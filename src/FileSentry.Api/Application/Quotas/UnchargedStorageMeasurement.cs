using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FileSentry.Api.Application.Quotas;

// Measures the uncharged bytes by listing the storage areas. With very many files that takes minutes, so
// the listing belongs to the application: it has its own scope and ends early only when the API stops.
public sealed class UnchargedStorageMeasurement(
    StorageCapacityGuard guard,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    ActiveUploadRegistry activeUploads,
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<UnchargedStorageMeasurement> logger) : IHostedService
{
    private const int LookupBatchSize = 500;

    // Call it only after storage was verified.
    public Task<long> GetBytesAsync(CancellationToken cancellationToken) =>
        guard.Uncharged.GetAsync(MeasureAsync, timeProvider, cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // The services that a listing uses must exist until it has ended.
    public Task StopAsync(CancellationToken cancellationToken) =>
        guard.Uncharged.WaitForMeasurementAsync(cancellationToken);

    private async Task<long> MeasureAsync()
    {
        // Canceled before the server waits for the requests in progress, so waiting uploads do not delay the stop.
        CancellationToken stopping = lifetime.ApplicationStopping;
        try
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
            long unchargedBytes = await ListAsync(dbContext, stopping);
            // The database can have been replaced meanwhile. The result is then wrong for this storage.
            return await storageIdentity.IsVerifiedAsync(dbContext, stopping)
                ? unchargedBytes
                : throw NotVerified();
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            // Filesystem exceptions carry storage paths, so only the type is logged.
            logger.Log(
                warningFilter.GetLevel("stored-bytes-unreadable", LogLevel.Error, LogLevel.Information),
                "Stored bytes could not be measured ({ExceptionType}). Uploads that wait for the result are rejected.",
                exception.GetType().Name);
            throw;
        }
    }

    // Lists all three areas once. A file that is being committed or promoted at that moment can
    // be counted although it is not a leftover; the next measurement corrects that.
    //
    // While a volume is gone, its files look deleted, and the result would be too low. The volume can be back at
    // the end, so storage is also checked when a file is missing, after every area, and after every batch of quarantine and clean storage.
    private async Task<long> ListAsync(
        FileSentryDbContext dbContext,
        CancellationToken cancellationToken)
    {
        long unchargedBytes = 0;
        foreach (StorageEntry entry in EnumerateFiles(storagePaths.TempRootPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Uploads in progress are covered by their reservations. The length is read after
            // this check, so a file that was moved away in the meantime counts as zero.
            if (!activeUploads.IsActive(entry.Name))
            {
                unchargedBytes += ReadLength(storagePaths.TempRootPath, entry.Name);
            }
        }

        ThrowIfNotVerified();
        unchargedBytes += await ListAsync(
            dbContext,
            storagePaths.QuarantineRootPath,
            FileStorageState.Quarantine,
            cancellationToken);
        unchargedBytes += await ListAsync(
            dbContext,
            storagePaths.CleanRootPath,
            FileStorageState.Clean,
            cancellationToken);
        return unchargedBytes;
    }

    private async Task<long> ListAsync(
        FileSentryDbContext dbContext,
        string root,
        FileStorageState chargedState,
        CancellationToken cancellationToken)
    {
        long unchargedBytes = 0;
        foreach (StorageEntry[] batch in EnumerateFiles(root).Chunk(LookupBatchSize))
        {
            string[] names = [.. batch.Select(entry => entry.Name)];
            // A record is charged for one copy, in the area its state names. A second copy in
            // the other area is uncharged.
            Dictionary<string, long> chargedSizes = await dbContext.FileRecords
                .AsNoTracking()
                .Where(record => names.Contains(record.StorageName)
                    && record.StorageState == chargedState)
                .ToDictionaryAsync(
                    record => record.StorageName,
                    record => record.SizeBytes,
                    StringComparer.Ordinal,
                    cancellationToken);
            foreach (string name in names)
            {
                unchargedBytes += Math.Max(
                    0,
                    ReadLength(root, name) - chargedSizes.GetValueOrDefault(name));
            }

            ThrowIfNotVerified();
        }

        // An area that was gone when its listing began has no batch.
        ThrowIfNotVerified();
        return unchargedBytes;
    }

    // Reads only the three markers. The database is compared at the end: one of another installation has no
    // records for these files, so the result would be too high and not too low.
    private void ThrowIfNotVerified()
    {
        if (!storageIdentity.IsVerified())
        {
            throw NotVerified();
        }
    }

    private static IOException NotVerified() => new("Storage was not verified while it was listed.");

    private static IEnumerable<StorageEntry> EnumerateFiles(string root) =>
        StorageInspector.EnumerateEntries(root).Where(entry =>
            entry.Kind is StorageEntryKind.RegularFile or StorageEntryKind.Unverifiable);

    private long ReadLength(string root, string name)
    {
        try
        {
            return new FileInfo(Path.Combine(root, name)).Length;
        }
        catch (FileNotFoundException)
        {
            // Storage can be lost now and be back at the next check.
            ThrowIfNotVerified();
            return 0;
        }
    }
}
