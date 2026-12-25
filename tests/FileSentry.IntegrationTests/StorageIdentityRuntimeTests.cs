using System.Net;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

// Storage that turns out to be wrong while the API runs. Every operation must stop without a change
// and continue once the right marker is back.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class StorageIdentityRuntimeTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly StorageMaintenanceTestContext _context = new(factory);
    private SwappedVolume? _swapped;

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync()
    {
        // After a failed assertion, so that later tests find the right storage.
        _swapped?.Restore();
        return _context.ResetAsync();
    }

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

    // The volume is replaced directly after the first check, so the bytes go to the wrong one, or between
    // the write and the commit, so they stay in the old one without a record.
    [Theory]
    [InlineData("quarantine", true)]
    [InlineData("quarantine", false)]
    [InlineData("clean", true)]
    [InlineData("clean", false)]
    public async Task Upload_IsNotAccepted_IfTheVolumeIsReplacedMeanwhile(string area, bool beforeTheWrite)
    {
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        using HttpClient client = _context.CreateClient(host);
        Guid owner = await _context.CreateOwnerAsync();
        gate().Checks = 0;
        if (beforeTheWrite)
        {
            gate().AfterCheck = () => _swapped ??= new SwappedVolume(factory, area);
        }
        else
        {
            gate().BeforeCheck = () => _swapped ??= gate().Checks == 2 ? new SwappedVolume(factory, area) : null;
        }

        await AssertStoppedAsync(await _context.UploadAsync(client, owner, SizedPdf(4096)));

        AssertSwappedVolumeIsUnchangedAndRestore();
        gate().AfterCheck = null;
        gate().BeforeCheck = null;
        Assert.Equal(0, await _context.GetChargedBytesAsync(owner));
        Assert.Empty(ListNames(factory.TempRootPath));
        // Without a record, these bytes are never served, and maintenance removes them.
        Assert.True(ListNames(factory.QuarantineRootPath).Count() <= (beforeTheWrite ? 0 : 1));
        Assert.Equal(
            HttpStatusCode.Accepted,
            (await _context.UploadAsync(client, owner, SizedPdf(4096))).StatusCode);
    }

    // In the wrong volume the file looks missing, which would be a final result.
    [Theory]
    [InlineData("quarantine")]
    [InlineData("clean")]
    public async Task Scan_GivesTheClaimBack_IfTheVolumeIsReplacedMeanwhile(string area)
    {
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        FileRecord waiting = await _context.InsertWaitingAsync("waiting");
        gate().Checks = 0;
        gate().AfterCheck = () => _swapped ??= new SwappedVolume(factory, area);

        Assert.False(await ProcessNextAsync(host));

        AssertSwappedVolumeIsUnchangedAndRestore();
        gate().AfterCheck = null;
        FileRecord released = (await _context.LoadRecordAsync(waiting.Id))!;
        Assert.Equal(FileRecordStatus.PendingScan, released.Status);
        Assert.Equal(0, released.ScanAttemptCount);
        Assert.True(File.Exists(_context.QuarantinePath(waiting.Id)));
    }

    // One run for each check that a complete run makes. Nothing may change after the volume was replaced,
    // also not in a volume that has files with the same names.
    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    [InlineData("clean")]
    public async Task Maintenance_StopsAtTheNextCheck_IfTheVolumeIsReplacedMeanwhile(string area)
    {
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        WriteRemovableFiles();
        // Not more than one removal relies on one check.
        var stored = new List<int>();
        gate().Checks = 0;
        gate().BeforeCheck = () => stored.Add(CountStoredFiles());
        Assert.Equal(
            StorageMaintenanceOutcome.Complete,
            (await _context.EnforceAsync(services: host.Services)).Outcome);
        int checks = gate().Checks;
        stored.Add(CountStoredFiles());
        Assert.Equal(0, stored[^1]);
        Assert.All(stored.Zip(stored.Skip(1)), step => Assert.InRange(step.First - step.Second, 0, 1));

        for (int check = 1; check <= checks; check++)
        {
            WriteRemovableFiles();
            string? before = null;
            gate().Checks = 0;
            gate().BeforeCheck = () =>
            {
                if (gate().Checks == check)
                {
                    _swapped = new SwappedVolume(factory, area);
                    before = SnapshotFiles();
                }
            };

            StorageMaintenanceReport report = await _context.EnforceAsync(services: host.Services);

            gate().BeforeCheck = null;
            Assert.NotEqual(StorageMaintenanceOutcome.Complete, report.Outcome);
            Assert.Equal(before, SnapshotFiles());
            AssertSwappedVolumeIsUnchangedAndRestore();
        }

        Assert.Equal(
            StorageMaintenanceOutcome.Complete,
            (await _context.EnforceAsync(services: host.Services)).Outcome);
    }

    // Replaced before the last check, nothing is deleted. Replaced directly after it, the bytes in the wrong
    // volume are gone, but the record must not say that the stored ones are.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerDelete_KeepsTheRecordAndItsCharge_IfTheVolumeIsReplacedMeanwhile(bool afterTheCheck)
    {
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        using HttpClient client = _context.CreateClient(host);
        FileRecord record = await InsertCleanAsync();
        SwapAt(gate(), 1, "clean", afterTheCheck);

        await AssertStoppedAsync(await _context.SendAsync(
            client, HttpMethod.Delete, $"/api/v1/files/{record.Id}", record.OwnerId));

        RestoreSwappedVolume(isUnchanged: !afterTheCheck);
        Assert.Equal(FileRecordStatus.Clean, (await _context.LoadRecordAsync(record.Id))!.Status);
        Assert.Equal(record.SizeBytes, await _context.GetChargedBytesAsync(record.OwnerId));
        Assert.True(File.Exists(_context.CleanPath(record.Id)));
    }

    // The first check is the one of the recovery, the second one is directly before the removal.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InfectedBytes_StayRecorded_IfTheVolumeIsReplacedMeanwhile(int check)
    {
        using WebApplicationFactory<Program> host = WithControlledGate(factory, out Func<ControlledStorageGate> gate);
        FileRecord infected = await InsertScannedAsync(ScanAttemptResult.Infected);
        SwapAt(gate(), check, "quarantine", afterTheCheck: true);

        await PrepareAsync(host);

        RestoreSwappedVolume(isUnchanged: check == 1);
        FileRecord kept = (await _context.LoadRecordAsync(infected.Id))!;
        Assert.Equal(FileRecordStatus.Infected, kept.Status);
        Assert.Equal(FileStorageState.Quarantine, kept.StorageState);
        Assert.True(File.Exists(_context.QuarantinePath(infected.Id)));

        gate().AfterCheck = null;
        await PrepareAsync(host);
        Assert.Equal(FileStorageState.Deleted, (await _context.LoadRecordAsync(infected.Id))!.StorageState);
        Assert.False(File.Exists(_context.QuarantinePath(infected.Id)));
    }

    private void SwapAt(ControlledStorageGate gate, int check, string area, bool afterTheCheck)
    {
        gate.Checks = 0;
        Action swap = () => _swapped ??= gate.Checks == check ? new SwappedVolume(factory, area) : null;
        gate.BeforeCheck = afterTheCheck ? null : swap;
        gate.AfterCheck = afterTheCheck ? swap : null;
    }

    private void RestoreSwappedVolume(bool isUnchanged)
    {
        if (isUnchanged)
        {
            AssertSwappedVolumeIsUnchangedAndRestore();
        }
        else
        {
            Assert.NotNull(_swapped);
            _swapped.Restore();
            _swapped = null;
        }
    }

    // Every request asks, so a lasting problem must not fill the log, and it must not become silent either.
    [Fact]
    public async Task LastingProblem_IsLoggedAgainOnlyAfterAnInterval_AndItsEndOnce()
    {
        var time = new SteppedTime();
        var log = new List<(LogLevel Level, string Message)>();
        var gate = new StorageIdentityGate(
            factory.Services.GetRequiredService<StoragePathProvider>(),
            new RepeatedWarningFilter(time),
            new ListLogger(log));
        string marker = await File.ReadAllTextAsync(Path.Combine(factory.CleanRootPath, StorageMarker.FileName));
        gate.Open(new StorageInstallation(Guid.Parse(marker.Trim().Split(' ')[^1]), DateTimeOffset.UtcNow));
        await using (await BreakAsync("clean", "missing"))
        {
            for (int request = 0; request < 50; request++)
            {
                Assert.False(gate.IsVerified());
            }

            (LogLevel _, string message) = Assert.Single(log, entry => entry.Level == LogLevel.Critical);
            Assert.StartsWith("Storage is not verified", message, StringComparison.Ordinal);
            Assert.DoesNotContain(factory.StorageRootPath, message, StringComparison.Ordinal);

            time.Now += RepeatedWarningFilter.Interval;
            Assert.False(gate.IsVerified());
            Assert.Equal(2, log.Count(entry => entry.Level == LogLevel.Critical));
        }

        Assert.True(gate.IsVerified());
        Assert.True(gate.IsVerified());
        Assert.Single(log, entry => entry.Level == LogLevel.Information);
    }

    private void WriteRemovableFiles()
    {
        for (int index = 0; index < 3; index++)
        {
            WriteFile(_context.NewTempPath(), 4, Old);
            WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
            WriteFile(_context.CleanPath(Guid.NewGuid()), 4, Old);
        }
    }

    private int CountStoredFiles() =>
        new[] { factory.TempRootPath, factory.QuarantineRootPath, factory.CleanRootPath }
            .Sum(root => StoredFiles(root).Length);

    private void AssertSwappedVolumeIsUnchangedAndRestore()
    {
        Assert.NotNull(_swapped);
        _swapped.AssertUnchanged();
        _swapped.Restore();
        _swapped = null;
    }

    private string SnapshotFiles() => string.Join('\n', Directory
        .GetFiles(factory.StorageRootPath, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal));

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

    private async Task<int> PrepareAsync(WebApplicationFactory<Program>? host = null)
    {
        await using AsyncServiceScope scope = (host ?? factory).Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FileScanProcessor>().PrepareDurableWorkAsync(default);
    }

    private async Task<bool> ProcessNextAsync(WebApplicationFactory<Program>? host = null)
    {
        await using AsyncServiceScope scope = (host ?? factory).Services.CreateAsyncScope();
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

    // Another volume in the place of an area: with the marker of another installation, and with files of
    // the same names but other content.
    private sealed class SwappedVolume
    {
        private readonly string _path;
        private readonly string _aside;
        private readonly string[] _names;

        public SwappedVolume(AuthenticationApiFactory factory, string area)
        {
            _path = Path.Combine(factory.StorageRootPath, area);
            _aside = _path + "-aside";
            Directory.Move(_path, _aside);
            Directory.CreateDirectory(_path);
            _names = [.. StoredFiles(_aside).Select(file => Path.GetFileName(file)!)];
            foreach (string name in _names)
            {
                WriteFile(Path.Combine(_path, name), 7, Old);
            }

            File.WriteAllText(
                Path.Combine(_path, StorageMarker.FileName), $"filesentry-storage 1 {area} {Guid.NewGuid():N}\n");
        }

        public void AssertUnchanged()
        {
            Assert.Equal(
                _names.Order(StringComparer.Ordinal),
                StoredFiles(_path).Select(file => Path.GetFileName(file)!).Order(StringComparer.Ordinal));
            Assert.All(StoredFiles(_path), file => Assert.Equal(7, new FileInfo(file).Length));
        }

        public void Restore()
        {
            Directory.Delete(_path, recursive: true);
            Directory.Move(_aside, _path);
        }
    }

    private sealed class SteppedTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ListLogger(List<(LogLevel Level, string Message)> entries) : ILogger<StorageIdentityGate>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception)));
    }
}
