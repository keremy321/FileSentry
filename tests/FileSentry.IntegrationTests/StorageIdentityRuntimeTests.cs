using System.Net;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Storage that turns out to be wrong while the API runs. Every operation must stop without a change
// and continue once the right marker is back.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageIdentityRuntimeTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    public static TheoryData<string, string> Problems()
    {
        var problems = new TheoryData<string, string>();
        foreach (string area in new[] { "temp", "quarantine", "clean" })
        {
            foreach (string kind in new[] { "missing", "foreign", "unreadable" })
            {
                problems.Add(area, kind);
            }
        }

        return problems;
    }

    [Theory]
    [MemberData(nameof(Problems))]
    public async Task Requests_AreRejectedWithoutAnyChange(string area, string kind)
    {
        using HttpClient client = _context.CreateClient();
        FileRecord record = await InsertCleanAsync();
        string path = $"/api/v1/files/{record.Id}";
        await using (await BreakAsync(area, kind))
        {
            string before = await _context.SnapshotAsync();

            await AssertStoppedAsync(await _context.UploadAsync(client, record.OwnerId, SizedPdf(4096)));
            await AssertStoppedAsync(await _context.SendAsync(client, HttpMethod.Get, path + "/download", record.OwnerId));
            await AssertStoppedAsync(await _context.SendAsync(client, HttpMethod.Delete, path, record.OwnerId));

            // The state of storage is no answer to someone else's identifier.
            HttpResponseMessage foreign = await _context.SendAsync(
                client, HttpMethod.Get, path + "/download", await _context.CreateOwnerAsync());
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            Assert.Equal(before, await _context.SnapshotAsync());
        }

        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, record.OwnerId, SizedPdf(4096))).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await _context.SendAsync(client, HttpMethod.Get, path + "/download", record.OwnerId)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await _context.SendAsync(client, HttpMethod.Delete, path, record.OwnerId)).StatusCode);
    }

    [Theory]
    [MemberData(nameof(Problems))]
    public async Task Worker_ScansPromotesAndDeletesNothing(string area, string kind)
    {
        FileRecord waiting = await _context.InsertWaitingAsync("waiting");
        FileRecord clean = await InsertScannedAsync(ScanAttemptResult.Clean);
        FileRecord infected = await InsertScannedAsync(ScanAttemptResult.Infected);
        await using (await BreakAsync(area, kind))
        {
            string before = await _context.SnapshotAsync();

            Assert.Equal(0, await PrepareAsync());
            Assert.False(await ProcessNextAsync());

            Assert.Equal(before, await _context.SnapshotAsync());
            Assert.Equal(FileRecordStatus.PendingScan, (await _context.LoadRecordAsync(waiting.Id))!.Status);
        }

        Assert.True(await PrepareAsync() > 0);
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(clean.Id))!.Status);
        Assert.True(File.Exists(_context.CleanPath(clean.Id)));
        Assert.Equal(FileRecordStatus.Infected, (await _context.LoadRecordAsync(infected.Id))!.Status);
        Assert.False(File.Exists(_context.QuarantinePath(infected.Id)));
    }

    // The storage changes after the worker started: the original must stay, and the file must wait.
    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("unreadable")]
    public async Task Promotion_KeepsTheOriginal_IfStorageChangesMeanwhile(string kind)
    {
        FileRecord record = await InsertScannedAsync(ScanAttemptResult.Clean);
        IAsyncDisposable? broken = null;
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            var workflow = ActivatorUtilities.CreateInstance<FileScanWorkflowService>(
                scope.ServiceProvider,
                (StoredFilePromotionObserver)(step =>
                {
                    if (step == StoredFilePromotionStep.OriginalUnneeded)
                    {
                        broken = BreakAsync("clean", kind).GetAwaiter().GetResult();
                    }
                }));
            await workflow.PrepareDurableWorkAsync(default);
        }

        Assert.NotNull(broken);
        Assert.True(File.Exists(_context.QuarantinePath(record.Id)));
        Assert.Equal(FileRecordStatus.Scanning, (await _context.LoadRecordAsync(record.Id))!.Status);
        await broken.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Problems))]
    public async Task Maintenance_IsSkipped_AndDeletesNothing(string area, string kind)
    {
        FileRecord orphan = NewRecord(Guid.NewGuid(), FileRecordStatus.PendingScan, FileStorageState.Quarantine);
        string[] removable =
        [
            WriteFile(_context.QuarantinePath(orphan.Id), 4, Old),
            WriteFile(_context.CleanPath(Guid.NewGuid()), 4, Old),
            WriteFile(_context.NewTempPath(), 4, Old)
        ];
        await using (await BreakAsync(area, kind))
        {
            string before = await _context.SnapshotAsync();

            StorageMaintenanceReport report = await _context.EnforceAsync();

            Assert.Equal(StorageMaintenanceOutcome.Skipped, report.Outcome);
            Assert.Equal(0, CountFindings(report));
            Assert.Equal(before, await _context.SnapshotAsync());
        }

        StorageMaintenanceReport repaired = await _context.EnforceAsync();

        // The markers are not reported either.
        Assert.Equal(StorageMaintenanceOutcome.Complete, repaired.Outcome);
        Assert.Equal(removable.Length, CountFindings(repaired));
        Assert.All(removable, path => Assert.False(File.Exists(path)));
    }

    private static long CountFindings(StorageMaintenanceReport report) =>
        Enum.GetValues<StorageFinding>().Sum(finding => report.Detected(finding));

    private static async Task AssertStoppedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(StorageIdentityGate.ErrorCode, await ReadProblemCodeAsync(response));
    }

    // Changes the marker of one area until the result is disposed.
    private async Task<IAsyncDisposable> BreakAsync(string area, string kind)
    {
        string marker = Path.Combine(factory.StorageRootPath, area, StorageMarker.FileName);
        byte[] content = await File.ReadAllBytesAsync(marker);
        if (kind == "missing")
        {
            File.Delete(marker);
        }
        else
        {
            await File.WriteAllTextAsync(
                marker,
                kind == "foreign" ? $"filesentry-storage 1 {area} {Guid.NewGuid():N}\n" : "damaged");
        }

        return new Repair(marker, content);
    }

    private async Task<int> PrepareAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().PrepareDurableWorkAsync(default);
    }

    private async Task<bool> ProcessNextAsync()
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().ProcessNextAsync(default);
    }

    private async Task<FileRecord> InsertCleanAsync()
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(), FileRecordStatus.Clean, FileStorageState.Clean);
        WriteFile(_context.CleanPath(record.Id), record.SizeBytes);
        await _context.InsertAsync(record);
        return record;
    }

    private async Task<FileRecord> InsertScannedAsync(ScanAttemptResult result)
    {
        FileRecord record = NewRecord(
            await _context.CreateOwnerAsync(), FileRecordStatus.Scanning, FileStorageState.Quarantine);
        record.ScanAttemptCount = 1;
        record.ScanningStartedAtUtc = record.CreatedAtUtc;
        record.ActiveScanAttemptId = Guid.NewGuid();
        WriteFile(_context.QuarantinePath(record.Id), record.SizeBytes);
        await _context.InsertAsync(record, new ScanAttempt
        {
            Id = record.ActiveScanAttemptId.Value,
            FileRecordId = record.Id,
            AttemptNumber = 1,
            StartedAtUtc = record.CreatedAtUtc,
            CompletedAtUtc = record.CreatedAtUtc,
            Result = result
        });
        return record;
    }

    private sealed class Repair(string marker, byte[] content) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await File.WriteAllBytesAsync(marker, content);
    }
}
