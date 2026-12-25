using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class StorageCapacityTests : IDisposable
{
    private const long MiB = 1024 * 1024;
    private const long MinimumFree = 100 * MiB;

    // Uploads leave this much room in clean storage for a promotion.
    private const long Headroom = 10 * MiB;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"filesentry-capacity-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ------------------------------------------------------------------ reservations

    [Fact]
    public void SharedFilesystem_UploadNeedsBothCopiesAndTheHeadroom_AndTheBoundaryIsExact()
    {
        var probe = new FakeProbe { Shared = MinimumFree + 20 * MiB + Headroom };
        StorageCapacityGuard guard = CreateGuard(probe);

        probe.Shared--;
        Assert.Null(guard.TryReserveUpload());
        Assert.Equal(0, guard.ReservedBytes);

        probe.Shared++;
        using StorageCapacityGuard.Reservation? reservation = guard.TryReserveUpload();
        Assert.NotNull(reservation);
        Assert.Equal(StorageCapacityGuard.UploadReservationBytes, guard.ReservedBytes);
    }

    [Fact]
    public void SharedFilesystem_ReservationsAddUp_UntilReleased()
    {
        StorageCapacityGuard guard = CreateGuard(new FakeProbe { Shared = MinimumFree + 40 * MiB + Headroom });

        StorageCapacityGuard.Reservation first = guard.TryReserveUpload()!;
        using StorageCapacityGuard.Reservation? second = guard.TryReserveUpload();
        Assert.NotNull(second);
        Assert.Null(guard.TryReserveUpload());

        first.Dispose();
        using StorageCapacityGuard.Reservation? third = guard.TryReserveUpload();
        Assert.NotNull(third);
    }

    [Fact]
    public void SeparateFilesystems_EachNeedOnlyTheirOwnCopy()
    {
        var probe = new FakeProbe();
        probe.Separate("temp", MinimumFree + 10 * MiB);
        probe.Separate("quarantine", MinimumFree + 10 * MiB);
        probe.Separate("clean", MinimumFree);
        StorageCapacityGuard guard = CreateGuard(probe);

        using StorageCapacityGuard.Reservation? first = guard.TryReserveUpload();
        Assert.NotNull(first);
        Assert.Null(guard.TryReserveUpload());
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    public void SeparateFilesystems_OneFullUploadArea_RejectsTheUpload(string fullArea)
    {
        var probe = new FakeProbe();
        foreach (string area in new[] { "temp", "quarantine", "clean" })
        {
            probe.Separate(area, MinimumFree + 10 * MiB - (area == fullArea ? 1 : 0));
        }

        Assert.Null(CreateGuard(probe).TryReserveUpload());
    }

    [Fact]
    public void PromotionAndUploads_ShareSpaceOnlyOnTheSameFilesystem()
    {
        var probe = new FakeProbe { Shared = MinimumFree + 25 * MiB + Headroom };
        StorageCapacityGuard guard = CreateGuard(probe);
        using (StorageCapacityGuard.Reservation? upload = guard.TryReserveUpload())
        {
            Assert.NotNull(upload);
            Assert.Null(guard.TryReservePromotion(5 * MiB + Headroom + 1));
            using StorageCapacityGuard.Reservation? promotion =
                guard.TryReservePromotion(5 * MiB + Headroom);
            Assert.NotNull(promotion);
        }

        using (StorageCapacityGuard.Reservation? promotion = guard.TryReservePromotion(5 * MiB + 1))
        {
            Assert.NotNull(promotion);
            Assert.Null(guard.TryReserveUpload());

            probe.Separate("clean", MinimumFree + 6 * MiB);
            using StorageCapacityGuard.Reservation? upload = guard.TryReserveUpload();
            Assert.NotNull(upload);
        }

        Assert.Equal(0, guard.ReservedBytes);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    [InlineData("neither")]
    public void UploadsThatOnlyReserveSpace_LeaveRoomToPromoteTheLargestFile(string separateArea)
    {
        var probe = new FakeProbe { Shared = MinimumFree + 95 * MiB };
        if (separateArea != "neither")
        {
            probe.Separate(separateArea, MinimumFree + 95 * MiB);
        }

        StorageCapacityGuard guard = CreateGuard(probe);
        while (guard.TryReserveUpload() is not null)
        {
        }

        Assert.NotEqual(0, guard.ReservedBytes);
        using StorageCapacityGuard.Reservation? promotion =
            guard.TryReservePromotion(FileIngestionService.MaximumFileSizeBytes);
        Assert.NotNull(promotion);
        // Promotions keep the minimum free, too.
        Assert.Null(guard.TryReservePromotion(FileIngestionService.MaximumFileSizeBytes));
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    [InlineData("clean")]
    public void OneFilesystemReportingDifferentFreeSpace_CountsTheLowestValue(string lowestArea)
    {
        // Directory quotas can do this. The other areas have plenty.
        var probe = new FakeProbe { Shared = long.MaxValue };
        probe.SharedWithOwnLimit(lowestArea, MinimumFree + 20 * MiB + Headroom - 1);
        StorageCapacityGuard guard = CreateGuard(probe);

        Assert.Null(guard.TryReserveUpload());
        Assert.Null(guard.TryReservePromotion(20 * MiB + Headroom));

        probe.SharedWithOwnLimit(lowestArea, MinimumFree + 20 * MiB + Headroom);
        using StorageCapacityGuard.Reservation? reservation = guard.TryReserveUpload();
        Assert.NotNull(reservation);
    }

    [Fact]
    public void Shrinking_ReturnsWhatTheActualSizeDoesNotNeed_AndNeverGrows()
    {
        StorageCapacityGuard guard = CreateGuard(
            new FakeProbe { Shared = MinimumFree + 26 * MiB + Headroom });
        StorageCapacityGuard.Reservation reservation = guard.TryReserveUpload()!;
        Assert.Null(guard.TryReserveUpload());

        reservation.ShrinkToFileSize(3 * MiB);
        Assert.Equal(6 * MiB, guard.ReservedBytes);
        using (StorageCapacityGuard.Reservation? second = guard.TryReserveUpload())
        {
            Assert.NotNull(second);
        }

        reservation.ShrinkToFileSize(5 * MiB);
        Assert.Equal(6 * MiB, guard.ReservedBytes);
        reservation.Dispose();
        reservation.ShrinkToFileSize(1);
        Assert.Equal(0, guard.ReservedBytes);
    }

    // ------------------------------------------------------------------ startup warning

    [Theory]
    [InlineData(long.MaxValue, long.MaxValue, null, null)]
    [InlineData(MinimumFree - 1, MinimumFree - 1, "UploadsAccepted=False", "CleanFilesFinished=False")]
    [InlineData(MinimumFree + 15 * MiB, MinimumFree + 15 * MiB, "UploadsAccepted=False", "CleanFilesFinished=True")]
    [InlineData(long.MaxValue, MinimumFree, "UploadsAccepted=True", "CleanFilesFinished=False")]
    public void Startup_WarnsOnce_WhenSpaceIsTooLow_WithoutPaths(
        long uploadAreas,
        long clean,
        string? uploads,
        string? promotions)
    {
        var probe = new FakeProbe { Shared = uploadAreas };
        if (clean != uploadAreas)
        {
            probe.Separate("clean", clean);
        }

        var logger = new ListLogger();
        StorageCapacityGuard guard = CreateGuard(probe, logger);

        guard.WarnIfSpaceIsInsufficientAtStartup();

        Assert.Equal(0, guard.ReservedBytes);
        if (uploads is null)
        {
            Assert.Empty(logger.Entries);
            return;
        }

        (LogLevel level, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains(uploads, message, StringComparison.Ordinal);
        Assert.Contains(promotions!, message, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableFreeSpace_IsReportedAsAnErrorOnlyOnce()
    {
        var logger = new ListLogger();
        StorageCapacityGuard guard = CreateGuard(new FakeProbe { UnreadableArea = "temp" }, logger);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.Null(guard.TryReserveUpload());
        }

        Assert.Equal(
            [LogLevel.Error, LogLevel.Debug, LogLevel.Debug],
            logger.Entries.Select(entry => entry.Level));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(MinimumFree - 1)]
    [InlineData(long.MinValue)]
    public void FreeSpaceBelowTheMinimum_RejectsEverything(long available)
    {
        StorageCapacityGuard guard = CreateGuard(new FakeProbe { Shared = available });

        Assert.Null(guard.TryReserveUpload());
        Assert.Null(guard.TryReservePromotion(1));
        Assert.Equal(0, guard.ReservedBytes);
    }

    [Theory]
    [InlineData("temp")]
    [InlineData("quarantine")]
    [InlineData("clean")]
    public void UnreadableFreeSpace_RejectsAndReservesNothing(string area)
    {
        var probe = new FakeProbe { Shared = long.MaxValue, UnreadableArea = area };
        StorageCapacityGuard guard = CreateGuard(probe);

        Assert.Null(guard.TryReserveUpload());
        Assert.Null(guard.TryReservePromotion(1));
        Assert.Equal(0, guard.ReservedBytes);

        probe.UnreadableArea = null;
        using StorageCapacityGuard.Reservation? reservation = guard.TryReserveUpload();
        Assert.NotNull(reservation);
    }

    [Fact]
    public async Task ParallelReservations_NeverExceedTheFreeSpace()
    {
        const int fitting = 7;
        StorageCapacityGuard guard = CreateGuard(new FakeProbe
        {
            Shared = MinimumFree + fitting * StorageCapacityGuard.UploadReservationBytes + Headroom + MiB
        });

        StorageCapacityGuard.Reservation?[] reservations = await Task.WhenAll(
            Enumerable.Range(0, 60).Select(_ => Task.Run(guard.TryReserveUpload)));

        Assert.Equal(fitting, reservations.Count(reservation => reservation is not null));
    }

    [Fact]
    public async Task Release_CannotHappenBetweenReadingFreeSpaceAndUsingIt()
    {
        // The first upload writes its bytes and ends while the second one is being decided. A
        // decision that combined the old free space with the already released reservation would
        // count those bytes nowhere.
        var probe = new FakeProbe { Shared = MinimumFree + 20 * MiB + Headroom };
        StorageCapacityGuard guard = CreateGuard(probe);
        StorageCapacityGuard.Reservation first = guard.TryReserveUpload()!;
        Task? release = null;
        probe.AfterRead = () =>
        {
            probe.Shared -= 10 * MiB;
            release = Task.Run(first.Dispose);
            // Completes only if nothing keeps the release out; otherwise this times out.
            release.Wait(TimeSpan.FromMilliseconds(300));
        };

        Assert.Null(guard.TryReserveUpload());

        probe.AfterRead = null;
        await release!;
        Assert.Equal(0, guard.ReservedBytes);
    }

    [Fact]
    public async Task Release_HappensExactlyOnce_HoweverOftenItIsDisposed()
    {
        StorageCapacityGuard guard = CreateGuard(new FakeProbe { Shared = long.MaxValue });
        StorageCapacityGuard.Reservation disposed = guard.TryReserveUpload()!;
        using StorageCapacityGuard.Reservation? kept = guard.TryReserveUpload();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(disposed.Dispose)));

        Assert.Equal(StorageCapacityGuard.UploadReservationBytes, guard.ReservedBytes);
    }

    // ------------------------------------------------------------------ real filesystem

    [Fact]
    public void Probe_ReadsRealSpace_AndIdentifiesSharedAndSeparateFilesystems()
    {
        string first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var probe = new StorageSpaceProbe();

        StorageSpace space = probe.Read(first);

        Assert.True(space.AvailableBytes > 0);
        Assert.Equal(space.FilesystemId, probe.Read(second).FilesystemId);
        if (Directory.Exists("/dev/shm")
            && new DriveInfo("/dev/shm").DriveFormat != new DriveInfo(first).DriveFormat)
        {
            Assert.NotEqual(space.FilesystemId, probe.Read("/dev/shm").FilesystemId);
        }
    }

    [Theory]
    [InlineData("btrfs", true)]
    [InlineData("zfs", true)]
    [InlineData("bcachefs", true)]
    [InlineData("ext4", false)]
    [InlineData("xfs", false)]
    public void PooledFilesystems_ShareSpaceAcrossDeviceNumbers(string format, bool shared)
    {
        string first = StorageSpaceProbe.GetFilesystemId(format, "0:41");

        Assert.Equal(first, StorageSpaceProbe.GetFilesystemId(format, "0:41"));
        Assert.Equal(shared, first == StorageSpaceProbe.GetFilesystemId(format, "0:42"));
        Assert.NotEqual(first, StorageSpaceProbe.GetFilesystemId("tmpfs", "0:42"));
    }

    [Fact]
    public void Probe_MissingDirectory_ThrowsInsteadOfReportingSpace()
    {
        Assert.ThrowsAny<IOException>(() =>
            new StorageSpaceProbe().Read(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void OutOfSpace_IsRecognizedFromARealFullDevice()
    {
        if (!File.Exists("/dev/full"))
        {
            return;
        }

        IOException exception = Assert.ThrowsAny<IOException>(() =>
        {
            using var device = new FileStream("/dev/full", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
            device.Write(new byte[1]);
        });

        Assert.True(StorageErrors.IsOutOfSpace(exception));
        Assert.False(StorageErrors.IsDestinationExists(exception));
        Assert.False(StorageErrors.IsOutOfSpace(new FileNotFoundException()));
    }

    // ------------------------------------------------------------------ uncharged bytes

    [Fact]
    public async Task UnchargedEstimate_IsReusedUntilItExpires_AndCountsAdditionsAtOnce()
    {
        var time = new ManualTime();
        var estimate = new UnchargedStorageEstimate();
        int measurements = 0;
        Task<long> Measure() => Task.FromResult(++measurements * 100L);

        Assert.Equal(100, await estimate.GetAsync(Measure, time, default));
        estimate.Add(7);
        Assert.Equal(107, await estimate.GetAsync(Measure, time, default));
        Assert.Equal(1, measurements);

        time.Now += UnchargedStorageEstimate.RefreshInterval;
        Assert.Equal(200, await estimate.GetAsync(Measure, time, default));
    }

    [Fact]
    public async Task UnchargedEstimate_KeepsBytesAddedDuringAMeasurement()
    {
        var estimate = new UnchargedStorageEstimate();

        long result = await estimate.GetAsync(
            () =>
            {
                estimate.Add(5);
                return Task.FromResult(100L);
            },
            new ManualTime(),
            default);

        Assert.Equal(105, result);
        Assert.Equal(105, estimate.CurrentBytes);
    }

    [Fact]
    public async Task UnchargedEstimate_FailedMeasurement_PropagatesAndIsRetried()
    {
        var time = new ManualTime();
        var estimate = new UnchargedStorageEstimate();

        await Assert.ThrowsAsync<IOException>(() =>
            estimate.GetAsync(() => throw new IOException(), time, default));
        Assert.Equal(3, await estimate.GetAsync(() => Task.FromResult(3L), time, default));

        time.Now += UnchargedStorageEstimate.RefreshInterval;
        await Assert.ThrowsAsync<IOException>(() =>
            estimate.GetAsync(() => throw new IOException(), time, default));
        await Assert.ThrowsAsync<IOException>(() =>
            estimate.GetAsync(() => throw new IOException(), time, default));
    }

    [Fact]
    public async Task UnchargedEstimate_CanceledCaller_NeitherStopsNorRestartsTheMeasurement()
    {
        var estimate = new UnchargedStorageEstimate();
        var listing = new TaskCompletionSource<long>();
        int measurements = 0;
        Task<long> Measure()
        {
            measurements++;
            return listing.Task;
        }

        for (int caller = 0; caller < 3; caller++)
        {
            using var cancellation = new CancellationTokenSource();
            Task<long> waiting = estimate.GetAsync(Measure, new ManualTime(), cancellation.Token);
            Assert.False(waiting.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        // Nobody waits while it ends.
        listing.SetResult(100);
        await estimate.WaitForMeasurementAsync(default);

        Assert.Equal(100, await estimate.GetAsync(Measure, new ManualTime(), default));
        Assert.Equal(1, measurements);
    }

    [Fact]
    public async Task UnchargedEstimate_FailureWhileOthersWait_FailsForAll_AndIsNotRepeatedForEach()
    {
        var estimate = new UnchargedStorageEstimate();
        var listing = new TaskCompletionSource<long>();
        int measurements = 0;
        Task<long> Measure()
        {
            measurements++;
            return listing.Task;
        }

        Task<long>[] waiting =
            [.. Enumerable.Range(0, 5).Select(_ => estimate.GetAsync(Measure, new ManualTime(), default))];
        listing.SetException(new IOException());

        foreach (Task<long> caller in waiting)
        {
            await Assert.ThrowsAsync<IOException>(() => caller);
        }

        Assert.Equal(1, measurements);
        listing = new TaskCompletionSource<long>();
        listing.SetResult(3);
        Assert.Equal(3, await estimate.GetAsync(Measure, new ManualTime(), default));
        Assert.Equal(2, measurements);
    }

    [Fact]
    public async Task UnchargedEstimate_LaterMeasurement_IsAwaitedByTheCallerThatStartsIt_WhileOthersUseTheLastResult()
    {
        var time = new ManualTime();
        var estimate = new UnchargedStorageEstimate();
        Assert.Equal(100, await estimate.GetAsync(() => Task.FromResult(100L), time, default));
        time.Now += UnchargedStorageEstimate.RefreshInterval;
        var listing = new TaskCompletionSource<long>();

        Task<long> starting = estimate.GetAsync(() => listing.Task, time, default);
        estimate.Add(7);
        Assert.Equal(107, await estimate.GetAsync(() => throw new InvalidOperationException(), time, default));
        Assert.False(starting.IsCompleted);

        listing.SetResult(200);
        Assert.Equal(207, await starting);
    }

    // ------------------------------------------------------------------ options

    [Fact]
    public void Options_Defaults_KeepOneGibibyteFree_AndDisableTheTotalCap()
    {
        var options = new StorageCapacityOptions();

        Assert.Equal(1024 * MiB, options.MinimumFreeBytes);
        Assert.Equal(0, options.MaximumTotalBytes);
        Assert.True(Validate(options).Succeeded);
    }

    [Theory]
    [InlineData(FileIngestionService.MaximumFileSizeBytes, 0, true)]
    [InlineData(FileIngestionService.MaximumFileSizeBytes - 1, 0, false)]
    [InlineData(0, 0, false)]
    [InlineData(-1, 0, false)]
    [InlineData(long.MaxValue, long.MaxValue, true)]
    [InlineData(MinimumFree, StorageCapacityGuard.UploadReservationBytes, true)]
    [InlineData(MinimumFree, StorageCapacityGuard.UploadReservationBytes - 1, false)]
    [InlineData(MinimumFree, -1, false)]
    public void Options_AreValidatedAtTheirBoundaries(long minimumFree, long maximumTotal, bool valid)
    {
        Assert.Equal(valid, Validate(new StorageCapacityOptions
        {
            MinimumFreeBytes = minimumFree,
            MaximumTotalBytes = maximumTotal
        }).Succeeded);
    }

    private static ValidateOptionsResult Validate(StorageCapacityOptions options) =>
        new StorageCapacityOptionsValidator().Validate(Options.DefaultName, options);

    private StorageCapacityGuard CreateGuard(
        FakeProbe probe,
        ILogger<StorageCapacityGuard>? logger = null) => new(
        new StoragePathProvider(
            Options.Create(new StorageOptions { RootPath = _root }),
            new TestEnvironment(_root)),
        probe,
        Options.Create(new StorageCapacityOptions { MinimumFreeBytes = MinimumFree }),
        new RepeatedWarningFilter(new ManualTime()),
        logger ?? NullLogger<StorageCapacityGuard>.Instance);

    private sealed class ListLogger : ILogger<StorageCapacityGuard>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    // Reports one shared filesystem unless an area was given its own.
    private sealed class FakeProbe : IStorageSpaceProbe
    {
        private readonly Dictionary<string, long> _separate = [];
        private readonly Dictionary<string, long> _ownLimits = [];

        public long Shared { get; set; }

        public string? UnreadableArea { get; set; }

        // Runs after free space was read, before the guard sees the last result.
        public Action? AfterRead { get; set; }

        public void Separate(string area, long availableBytes) => _separate[area] = availableBytes;

        // On the shared filesystem, but with its own amount of free space.
        public void SharedWithOwnLimit(string area, long availableBytes) =>
            _ownLimits[area] = availableBytes;

        public StorageSpace Read(string directoryPath)
        {
            string area = Path.GetFileName(directoryPath);
            if (area == UnreadableArea)
            {
                throw new UnauthorizedAccessException();
            }

            StorageSpace space = _separate.TryGetValue(area, out long availableBytes)
                ? new StorageSpace(area, availableBytes)
                : new StorageSpace("shared", _ownLimits.GetValueOrDefault(area, Shared));
            if (area == "clean")
            {
                AfterRead?.Invoke();
            }

            return space;
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "FileSentry.UnitTests";

        public string ContentRootPath { get; set; } = contentRoot;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
