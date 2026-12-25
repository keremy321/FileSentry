using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static FileSentry.IntegrationTests.StorageMaintenanceTestContext;

namespace FileSentry.IntegrationTests;

[Collection(StorageMaintenanceCollection.Name)]
public sealed partial class StorageMaintenanceRunMetricsTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private const int FindingCount = 20;

    private readonly StorageMaintenanceTestContext _context = new(factory);

    public Task InitializeAsync() => _context.ResetAsync();

    public Task DisposeAsync() => _context.ResetAsync();

    [Theory]
    [InlineData(StorageMaintenanceMode.ReportOnly, "report_only")]
    [InlineData(StorageMaintenanceMode.Enforce, "enforce")]
    public async Task CompleteRun_HasTheNumbersOfItsLogLine(StorageMaintenanceMode mode, string modeName)
    {
        await CreateFindingsAsync();
        using WebApplicationFactory<Program> host = _context.WithInterceptors();
        using var metrics = new Recorder(host);
        long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        StorageMaintenanceReport report = await _context.RunAsync(mode, EnableRetention, host.Services);

        Dictionary<string, (long Detected, long Resolved)> logged = ReadLogLine(factory.LogMessages.Single(message =>
            message.Contains($"{report.CorrelationId} completed in", StringComparison.Ordinal)));
        Assert.Equal(6, logged.Count);
        Assert.Equal(mode == StorageMaintenanceMode.Enforce ? 6 : 0, logged.Values.Sum(value => value.Resolved));
        Assert.Equal(
            logged.Where(entry => entry.Value.Resolved > 0).ToDictionary(entry => entry.Key, entry => entry.Value.Resolved),
            metrics.Resolved);

        Dictionary<string, long> findings = metrics.ReadFindings();
        Assert.Equal(FindingCount, findings.Count);
        Assert.Equal(
            logged.ToDictionary(entry => entry.Key, entry => entry.Value.Detected),
            findings.Where(entry => entry.Value > 0).ToDictionary());
        Assert.Equal([$"{modeName} complete"], metrics.Runs);
        Assert.Equal([$"complete {report.Duration.TotalSeconds.ToString(CultureInfo.InvariantCulture)}"], metrics.Durations);
        Assert.InRange(metrics.ReadLastComplete()!.Value, before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task SkippedRun_ReportsNothingAsChecked()
    {
        using WebApplicationFactory<Program> host = _context.WithInterceptors();
        using var metrics = new Recorder(host);
        await using DatabaseSession other = await _context.OpenSessionAsync();
        await other.ExecuteAsync("SELECT pg_advisory_lock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));

        await _context.EnforceAsync(services: host.Services);

        // PostgreSQL can release the lock of a closed session a moment later, during the next test.
        await other.ExecuteAsync("SELECT pg_advisory_unlock(@key)", ("key", StorageLockKeys.MaintenanceRunKey));
        Assert.Equal(["enforce skipped"], metrics.Runs);
        Assert.Empty(metrics.ReadFindings());
        Assert.Null(metrics.ReadLastComplete());
    }

    [Theory]
    [InlineData(false, "failed")]
    [InlineData(true, "incomplete")]
    public async Task InterruptedRun_CountsOnlyWhatItRemoved(bool shutdown, string outcome)
    {
        // The temp pass removes this file before the records pass ends.
        string temp = WriteFile(_context.NewTempPath(), 4, Old);
        using var stopping = new CancellationTokenSource();
        var interruption = new CommandPauseInterceptor(command =>
        {
            if (!command.CommandText.Contains("ORDER BY f.\"Id\"", StringComparison.Ordinal))
            {
                return false;
            }

            if (shutdown)
            {
                stopping.Cancel();
                stopping.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("Simulated failure.");
        });
        using WebApplicationFactory<Program> host = _context.WithInterceptors(interruption);
        using var metrics = new Recorder(host);

        await Assert.ThrowsAnyAsync<Exception>(() => _context.RunAsync(
            StorageMaintenanceMode.Enforce, services: host.Services, cancellationToken: stopping.Token));

        Assert.False(File.Exists(temp));
        Assert.Equal([$"enforce {outcome}"], metrics.Runs);
        Assert.Equal(new Dictionary<string, long> { ["expired_temp_file"] = 1 }, metrics.Resolved);
        Assert.Empty(metrics.ReadFindings());
        Assert.Null(metrics.ReadLastComplete());
    }

    [Fact]
    public async Task UnverifiableArea_MakesTheRunIncomplete()
    {
        var clock = new AdjustableTimeProvider();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var metrics = new Recorder(host);
        await _context.EnforceAsync(services: host.Services);
        long? lastComplete = metrics.ReadLastComplete();
        Assert.NotNull(lastComplete);
        clock.Offset = TimeSpan.FromHours(1);

        // The marker is still found through the link, but an area that is a link is not trusted.
        string moved = factory.CleanRootPath + "-moved";
        Directory.Move(factory.CleanRootPath, moved);
        Directory.CreateSymbolicLink(factory.CleanRootPath, moved);
        try
        {
            await _context.EnforceAsync(services: host.Services);
        }
        finally
        {
            Directory.Delete(factory.CleanRootPath);
            Directory.Move(moved, factory.CleanRootPath);
        }

        Assert.Equal(["enforce complete", "enforce incomplete"], metrics.Runs);
        Assert.Equal(new Dictionary<string, long> { ["unverifiable_root"] = 1 }, metrics.ReadFindings());
        Assert.Equal(lastComplete, metrics.ReadLastComplete());
    }

    [Fact]
    public async Task StorageThatIsNotVerified_SkipsTheRun()
    {
        var clock = new AdjustableTimeProvider();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var metrics = new Recorder(host);
        await _context.EnforceAsync(services: host.Services);
        long? lastComplete = metrics.ReadLastComplete();
        var findings = metrics.ReadFindings();
        clock.Offset = TimeSpan.FromHours(1);

        string moved = factory.CleanRootPath + "-moved";
        Directory.Move(factory.CleanRootPath, moved);
        try
        {
            await _context.EnforceAsync(services: host.Services);
        }
        finally
        {
            Directory.Move(moved, factory.CleanRootPath);
        }

        Assert.Equal(["enforce complete", "enforce skipped"], metrics.Runs);
        // A skipped run found nothing and does not replace what the last run found.
        Assert.NotEmpty(findings);
        Assert.Equal(findings, metrics.ReadFindings());
        Assert.Equal(lastComplete, metrics.ReadLastComplete());
    }

    // Expired items that wait for a later run were found, so everything was checked.
    [Theory]
    [InlineData(StorageMaintenanceMode.Enforce, "expired_temp_file", 2)]
    [InlineData(StorageMaintenanceMode.Enforce, "expired_failed_scan", 1)]
    [InlineData(StorageMaintenanceMode.Enforce, "expired_deleted_record", 1)]
    [InlineData(StorageMaintenanceMode.ReportOnly, "expired_temp_file", 2)]
    [InlineData(StorageMaintenanceMode.ReportOnly, "expired_failed_scan", 1)]
    [InlineData(StorageMaintenanceMode.ReportOnly, "expired_deleted_record", 1)]
    public async Task ReachedCleanupLimit_IsVisibleInACompleteRun(
        StorageMaintenanceMode mode, string finding, int detected)
    {
        await CreateFindingsAsync();
        await CreateFindingsAsync();
        if (finding != "expired_temp_file")
        {
            foreach (string name in ListNames(factory.TempRootPath))
            {
                File.Delete(Path.Combine(factory.TempRootPath, name));
            }
        }

        using WebApplicationFactory<Program> host = _context.WithInterceptors();
        using var metrics = new Recorder(host);

        // Only one cleanup has something to do.
        await _context.RunAsync(mode, options =>
        {
            options.MaximumActionsPerPass = 1;
            options.ScanFailedRetentionDays = finding == "expired_failed_scan" ? 1 : 0;
            options.DeletedRecordRetentionDays = finding == "expired_deleted_record" ? 1 : 0;
        }, host.Services);

        bool enforce = mode == StorageMaintenanceMode.Enforce;
        Assert.Equal([enforce ? "enforce complete" : "report_only complete"], metrics.Runs);
        Assert.Equal(detected, metrics.ReadFindings()[finding]);
        Assert.Equal(enforce ? 1 : 0, metrics.Resolved.GetValueOrDefault(finding));
        Assert.NotNull(metrics.ReadLastComplete());
    }

    [Fact]
    public async Task OpenCircuitBreaker_IsVisibleInACompleteRun()
    {
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        WriteFile(_context.QuarantinePath(Guid.NewGuid()), 4, Old);
        using WebApplicationFactory<Program> host = _context.WithInterceptors();
        using var metrics = new Recorder(host);

        await _context.EnforceAsync(options => options.MaximumActionsPerPass = 1, host.Services);

        Assert.Equal(["enforce complete"], metrics.Runs);
        Assert.Empty(metrics.Resolved);
        Assert.Equal(1, metrics.ReadFindings()["circuit_open"]);
        Assert.Equal(2, metrics.ReadFindings()["orphaned_file"]);
        Assert.NotNull(metrics.ReadLastComplete());
    }

    [Fact]
    public async Task ACheckOfSeveralRuns_IsCompleteOnlyInTheLastOne_AndCountsEachRemovalOnce()
    {
        await CreateFindingsAsync();
        var clock = new SteppingClock { Step = TimeSpan.FromMinutes(2) };
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var metrics = new Recorder(host);

        StorageMaintenanceReport report = await RunAsync();
        while (report.Outcome == StorageMaintenanceOutcome.Incomplete)
        {
            Assert.InRange(metrics.Runs.Count, 1, 20);
            Assert.Null(metrics.ReadLastComplete());
            Assert.All(metrics.ReadFindings(), finding => Assert.True(finding.Value > 0));
            Assert.Equal(1, metrics.ReadFindings()["expired_temp_file"]);
            report = await RunAsync();
        }

        Assert.True(metrics.Runs.Count > 1);
        Assert.Equal(
            [.. Enumerable.Repeat("enforce incomplete", metrics.Runs.Count - 1), "enforce complete"],
            metrics.Runs);
        Assert.NotNull(metrics.ReadLastComplete());
        Dictionary<string, (long Detected, long Resolved)> logged = ReadLogLine(factory.LogMessages.Single(message =>
            message.Contains($"{report.CorrelationId} completed in", StringComparison.Ordinal)));
        Assert.Equal(6, logged.Values.Sum(value => value.Resolved));
        Assert.Equal(
            logged.Where(entry => entry.Value.Resolved > 0).ToDictionary(entry => entry.Key, entry => entry.Value.Resolved),
            metrics.Resolved);
        Dictionary<string, long> findings = metrics.ReadFindings();
        Assert.Equal(FindingCount, findings.Count);
        Assert.Equal(
            logged.ToDictionary(entry => entry.Key, entry => entry.Value.Detected),
            findings.Where(entry => entry.Value > 0).ToDictionary());

        Task<StorageMaintenanceReport> RunAsync() => _context.EnforceAsync(
            options =>
            {
                EnableRetention(options);
                options.MaximumRunMinutes = 1;
            },
            host.Services);
    }

    // The own process proves what is really sent, and that no other host of the tests adds to it.
    [Fact]
    public async Task ExportedMetrics_AreEqualToTheLogLine_AndNameNothingStored()
    {
        Guid[] ids = await CreateFindingsAsync();
        WriteFile(Path.Combine(factory.QuarantineRootPath, "evil-name.pdf"), 4, Old);
        string[] names = [.. new[] { factory.TempRootPath, factory.QuarantineRootPath, factory.CleanRootPath }
            .SelectMany(ListNames)];
        await using var receiver = new OtlpReceiver();
        (ApiProcess api, HttpClient client) = await ApiProcess.StartAsync(factory, new Dictionary<string, string>
        {
            ["Telemetry__Endpoint"] = receiver.Endpoint,
            ["Storage__RootPath"] = factory.StorageRootPath,
            ["StorageMaintenance__Enabled"] = "true",
            ["StorageMaintenance__Mode"] = "Enforce",
            ["StorageMaintenance__StartupDelaySeconds"] = "0",
            ["StorageMaintenance__MinimumAgeMinutes"] = "15",
            ["StorageMaintenance__ScanFailedRetentionDays"] = "1",
            ["StorageMaintenance__DeletedRecordRetentionDays"] = "1"
        });
        await using ApiProcess _ = api;
        client.Dispose();
        await WaitUntilAsync(() => CompletedLine().IsMatch(api.Output), "the run completed", () => api.Output);
        // Stopping waits for the end of the run and then sends the last values.
        await api.StopAsync();

        byte[] body = receiver.Requests[^1].Body;
        List<OtlpMetrics.Point> points = [.. new OtlpMetrics(body).Points.Where(point =>
            point.Name.StartsWith("filesentry.maintenance.", StringComparison.Ordinal))];
        Assert.Equal(
            [
                "duration, Histogram, s, filesentry.maintenance.outcome",
                "findings, Gauge, {finding}, filesentry.maintenance.finding",
                "last_complete, Gauge, s, ",
                "resolved, Counter, {finding}, filesentry.maintenance.finding",
                "runs, Counter, {run}, filesentry.maintenance.mode+filesentry.maintenance.outcome"
            ],
            points.Select(point => $"{point.Name["filesentry.maintenance.".Length..]}, {point.Instrument}, "
                    + $"{point.Unit}, {string.Join('+', point.Attributes.Keys.Order(StringComparer.Ordinal))}")
                .Distinct()
                .Order(StringComparer.Ordinal));
        Dictionary<string, (long Detected, long Resolved)> logged = ReadLogLine(CompletedLine().Match(api.Output).Value);
        Assert.Equal(7, logged.Count);
        Assert.Equal(FindingCount, Values("findings").Count);
        Assert.Equal(1, points.Single(point => point.Name == "filesentry.maintenance.runs").Value);
        Assert.Equal(1, points.Single(point => point.Name == "filesentry.maintenance.duration").Value);
        Assert.Equal(
            logged.ToDictionary(entry => entry.Key, entry => entry.Value.Detected),
            Values("findings").Where(entry => entry.Value > 0).ToDictionary());
        Assert.Equal(
            logged.Where(entry => entry.Value.Resolved > 0).ToDictionary(entry => entry.Key, entry => entry.Value.Resolved),
            Values("resolved"));

        string text = Encoding.UTF8.GetString(body);
        string[] forbidden =
        [
            factory.StorageRootPath, "evil-name", "maintenance.pdf", .. names,
            .. ids.SelectMany(id => new[] { id.ToString(), id.ToString("N") })
        ];
        Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));

        Dictionary<string, long> Values(string metric) => points
            .Where(point => point.Name == $"filesentry.maintenance.{metric}")
            .ToDictionary(point => point.Attributes["filesentry.maintenance.finding"], point => (long)point.Value);
    }

    private static void EnableRetention(StorageMaintenanceOptions options)
    {
        options.ScanFailedRetentionDays = 1;
        options.DeletedRecordRetentionDays = 1;
    }

    // One of each finding that can be resolved except an interrupted promotion, a second orphan, and
    // missing bytes, which are never resolved.
    private async Task<Guid[]> CreateFindingsAsync()
    {
        Guid ownerId = await _context.CreateOwnerAsync();
        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-10);
        FileRecord missing = NewRecord(ownerId, FileRecordStatus.Clean, FileStorageState.Clean, 8);
        FileRecord failed = NewRecord(ownerId, FileRecordStatus.ScanFailed, FileStorageState.Quarantine, 8, old);
        failed.ScanCompletedAtUtc = old;
        FileRecord deleted = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8);
        FileRecord expired = NewRecord(ownerId, FileRecordStatus.Deleted, FileStorageState.Deleted, 8, old);
        await _context.InsertAsync(missing, failed, deleted, expired);
        Guid[] orphans = [Guid.NewGuid(), Guid.NewGuid()];
        WriteFile(_context.QuarantinePath(failed.Id), 8, Old);
        WriteFile(_context.CleanPath(deleted.Id), 8, Old);
        WriteFile(_context.QuarantinePath(orphans[0]), 4, Old);
        WriteFile(_context.QuarantinePath(orphans[1]), 4, Old);
        WriteFile(_context.NewTempPath(), 4, Old);
        return [ownerId, missing.Id, failed.Id, deleted.Id, expired.Id, .. orphans];
    }

    // "Findings=OrphanedFile=2/1" becomes orphaned_file with 2 detected and 1 resolved.
    private static Dictionary<string, (long Detected, long Resolved)> ReadLogLine(string line) =>
        line[(line.IndexOf("Findings=", StringComparison.Ordinal) + "Findings=".Length)..].Trim()
            .Split(',')
            .Select(finding => finding.Split('=', '/'))
            .ToDictionary(
                parts => WordStart().Replace(parts[0], "_$0").ToLowerInvariant(),
                parts => (long.Parse(parts[1], CultureInfo.InvariantCulture),
                    parts.Length > 2 ? long.Parse(parts[2], CultureInfo.InvariantCulture) : 0));

    [GeneratedRegex("(?<!^)[A-Z]")]
    private static partial Regex WordStart();

    [GeneratedRegex("Storage maintenance run [0-9a-f]+ completed in .*")]
    private static partial Regex CompletedLine();

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    // Reads the metrics of one host. Listeners see the meters of all hosts in this process.
    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _findings = [];
        private long? _lastComplete;

        public Recorder(WebApplicationFactory<Program> host)
        {
            Meter meter = host.Services.GetRequiredService<FileSentryMeter>().Meter;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                string text = Join(tags);
                switch (instrument.Name)
                {
                    case "filesentry.maintenance.runs":
                        Assert.Equal(1, value);
                        Runs.Add(text);
                        break;
                    case "filesentry.maintenance.resolved":
                        Resolved[text] = Resolved.GetValueOrDefault(text) + value;
                        break;
                    case "filesentry.maintenance.findings":
                        _findings.Add(text, value);
                        break;
                    case "filesentry.maintenance.last_complete":
                        _lastComplete = value;
                        break;
                }
            });
            _listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
                Durations.Add($"{Join(tags)} {value.ToString(CultureInfo.InvariantCulture)}"));
            _listener.Start();
        }

        public List<string> Runs { get; } = [];

        public List<string> Durations { get; } = [];

        public Dictionary<string, long> Resolved { get; } = [];

        public Dictionary<string, long> ReadFindings()
        {
            ReadGauges();
            return new Dictionary<string, long>(_findings);
        }

        public long? ReadLastComplete()
        {
            ReadGauges();
            return _lastComplete;
        }

        public void Dispose() => _listener.Dispose();

        private void ReadGauges()
        {
            _findings.Clear();
            _lastComplete = null;
            _listener.RecordObservableInstruments();
        }

        private static string Join(ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            string.Join(' ', tags.ToArray().Select(tag => tag.Value));
    }
}
