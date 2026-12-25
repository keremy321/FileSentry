using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Quotas;

// Keeps the configured minimum free space available on every filesystem FileSentry writes to.
// A free-space check alone cannot do that, because concurrent writers would all pass it before
// any of them writes. Each writer therefore reserves its worst case first, and a reservation is
// granted only if free space covers it together with every outstanding reservation on the same
// filesystem.
//
// A reservation is never reduced while its bytes are being written, so those bytes count twice
// (as used space and as reserved) until it is released. That can reject an upload that would
// have fitted, but it can never admit one that does not. Once a body was received completely,
// its reservation shrinks to the actual file size.
//
// Uploads also leave room for one more file in clean storage, so that uploads which only reserve
// space cannot keep files that were already scanned from being promoted.
//
// Reservations live in this process; the supported deployment runs one API process.
public sealed class StorageCapacityGuard(
    StoragePathProvider storagePaths,
    IStorageSpaceProbe spaceProbe,
    IOptions<StorageCapacityOptions> options,
    RepeatedWarningFilter warningFilter,
    ILogger<StorageCapacityGuard> logger)
{
    // The temp file plus the full copy in quarantine, which exist at the same time.
    public const long UploadReservationBytes = 2 * FileIngestionService.MaximumFileSizeBytes;

    private const int AreaCount = 3;
    private const int CleanArea = 2;

    private readonly Lock _gate = new();
    private readonly long[] _reservedByArea = new long[AreaCount];

    // Shared with the promotion workflow, which reports the same shortage.
    public RepeatedWarningFilter WarningFilter => warningFilter;

    // Stored bytes that no record is charged for; used only by the total cap.
    public UnchargedStorageEstimate Uncharged { get; } = new();

    // Every outstanding reservation, across all areas.
    public long ReservedBytes
    {
        get
        {
            lock (_gate)
            {
                return _reservedByArea.Sum();
            }
        }
    }

    // Without the lock, which is held while the disk is read. Only for the metrics: two areas read one
    // after the other can belong to different moments.
    public long ReadReservedBytes(StorageArea area) => Volatile.Read(ref _reservedByArea[(int)area]);

    // Returns null when the space is not available or cannot be determined.
    public Reservation? TryReserveUpload() => TryReserve(
        tempBytes: FileIngestionService.MaximumFileSizeBytes,
        quarantineBytes: FileIngestionService.MaximumFileSizeBytes,
        cleanBytes: 0,
        promotionHeadroomBytes: FileIngestionService.MaximumFileSizeBytes);

    // The copy in clean storage that exists next to the quarantined file during promotion.
    // Returns null when the space is not available or cannot be determined.
    public Reservation? TryReservePromotion(long sizeBytes) => TryReserve(
        tempBytes: 0,
        quarantineBytes: 0,
        cleanBytes: sizeBytes,
        promotionHeadroomBytes: 0);

    // Rejections and deferrals look like normal operation from outside, and readiness does not
    // cover them, so a deployment that starts with too little space is told so once.
    public void WarnIfSpaceIsInsufficientAtStartup()
    {
        bool uploadFits;
        bool promotionFits;
        using (Reservation? upload = TryReserveUpload())
        {
            uploadFits = upload is not null;
        }

        using (Reservation? promotion = TryReservePromotion(FileIngestionService.MaximumFileSizeBytes))
        {
            promotionFits = promotion is not null;
        }

        if (!uploadFits || !promotionFits)
        {
            logger.LogWarning(
                "Free storage space is unknown or too low to keep {MinimumFreeBytes} bytes free. UploadsAccepted={UploadsAccepted}, CleanFilesFinished={CleanFilesFinished}; unfinished files stay in Scanning. Free some space or lower StorageCapacity:MinimumFreeBytes. Health checks do not report this.",
                options.Value.MinimumFreeBytes,
                uploadFits,
                promotionFits);
        }
    }

    private Reservation? TryReserve(
        long tempBytes,
        long quarantineBytes,
        long cleanBytes,
        long promotionHeadroomBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cleanBytes);
        long[] requested = [tempBytes, quarantineBytes, cleanBytes];

        // Free space is read under the lock: a value read earlier could predate bytes written
        // under a reservation that has been released since.
        lock (_gate)
        {
            if (ReadSpace() is not StorageSpace[] space || !Fits(space, requested, promotionHeadroomBytes))
            {
                return null;
            }

            for (int area = 0; area < AreaCount; area++)
            {
                _reservedByArea[area] += requested[area];
            }
        }

        return new Reservation(this, requested);
    }

    private StorageSpace[]? ReadSpace()
    {
        try
        {
            // Indexed by StorageArea. Every area is read, because a reservation in one area
            // also counts against the others on the same filesystem.
            return
            [
                spaceProbe.Read(storagePaths.TempRootPath),
                spaceProbe.Read(storagePaths.QuarantineRootPath),
                spaceProbe.Read(storagePaths.CleanRootPath)
            ];
        }
        catch (Exception exception)
        {
            // Unknown free space must be treated as none, whatever the failure was. Filesystem
            // exceptions carry storage paths, so only the type is logged.
            logger.Log(
                warningFilter.GetLevel("free-space-unreadable", LogLevel.Error, LogLevel.Debug),
                "Free storage space could not be determined ({ExceptionType}).",
                exception.GetType().Name);
            return null;
        }
    }

    private bool Fits(StorageSpace[] space, long[] requested, long promotionHeadroomBytes)
    {
        for (int area = 0; area < AreaCount; area++)
        {
            if (requested[area] == 0)
            {
                continue;
            }

            long neededBytes = space[CleanArea].FilesystemId == space[area].FilesystemId
                ? promotionHeadroomBytes
                : 0;
            long availableBytes = long.MaxValue;
            for (int other = 0; other < AreaCount; other++)
            {
                if (space[other].FilesystemId == space[area].FilesystemId)
                {
                    neededBytes += _reservedByArea[other] + requested[other];
                    // Directory quotas can report different free space on one filesystem.
                    availableBytes = Math.Min(availableBytes, space[other].AvailableBytes);
                }
            }

            // Both operands are non-negative once the first test passed, so nothing overflows.
            long minimumFreeBytes = options.Value.MinimumFreeBytes;
            if (availableBytes < minimumFreeBytes
                || neededBytes > availableBytes - minimumFreeBytes)
            {
                return false;
            }
        }

        return true;
    }

    // Lowers every amount of a reservation to at most the given number of bytes per area.
    private void Reduce(long[] amounts, long maximumBytesPerArea)
    {
        lock (_gate)
        {
            for (int area = 0; area < AreaCount; area++)
            {
                long remaining = Math.Min(amounts[area], maximumBytesPerArea);
                _reservedByArea[area] -= amounts[area] - remaining;
                amounts[area] = remaining;
            }
        }
    }

    // Released exactly once, however often it is disposed. Dispose it only after the bytes it
    // covers were moved, deleted, or deliberately kept.
    public sealed class Reservation : IDisposable
    {
        private readonly long[] _amounts;
        private readonly StorageCapacityGuard _guard;

        internal Reservation(StorageCapacityGuard guard, long[] amounts)
        {
            _guard = guard;
            _amounts = amounts;
        }

        // Gives back what an upload of this actual size can no longer use. The temp file keeps
        // its share although it is already written, because the total cap counts an upload in
        // progress only through its reservation.
        public void ShrinkToFileSize(long sizeBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes);
            _guard.Reduce(_amounts, sizeBytes);
        }

        // Nothing is left to give back after the first call.
        public void Dispose() => _guard.Reduce(_amounts, 0);
    }
}
