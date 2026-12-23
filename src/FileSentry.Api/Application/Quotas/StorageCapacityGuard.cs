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
// have fitted, but it can never admit one that does not.
//
// Reservations live in this process; the supported deployment runs one API process.
public sealed class StorageCapacityGuard(
    StoragePathProvider storagePaths,
    IStorageSpaceProbe spaceProbe,
    IOptions<StorageCapacityOptions> options,
    ILogger<StorageCapacityGuard> logger)
{
    // The temp file plus a second full copy in quarantine. The move is a rename when both are on
    // one mount, but separate mounts of the same filesystem need a copy, and neither device
    // numbers nor free space reveal which applies. The copy is therefore always assumed.
    public const long UploadReservationBytes = 2 * FileIngestionService.MaximumFileSizeBytes;

    private const int AreaCount = 3;

    private readonly Lock _gate = new();
    private readonly long[] _reservedByArea = new long[AreaCount];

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

    // Returns null when the space is not available or cannot be determined.
    public Reservation? TryReserveUpload() => TryReserve(
        tempBytes: FileIngestionService.MaximumFileSizeBytes,
        quarantineBytes: FileIngestionService.MaximumFileSizeBytes,
        cleanBytes: 0);

    // The copy in clean storage that exists next to the quarantined file during promotion.
    // Returns null when the space is not available or cannot be determined.
    public Reservation? TryReservePromotion(long sizeBytes) => TryReserve(
        tempBytes: 0,
        quarantineBytes: 0,
        cleanBytes: sizeBytes);

    private Reservation? TryReserve(long tempBytes, long quarantineBytes, long cleanBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cleanBytes);
        long[] requested = [tempBytes, quarantineBytes, cleanBytes];

        // Free space is read under the lock: a value read earlier could predate bytes written
        // under a reservation that has been released since.
        lock (_gate)
        {
            if (ReadSpace() is not StorageSpace[] space || !Fits(space, requested))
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
            logger.LogError(
                "Free storage space could not be determined ({ExceptionType}).",
                exception.GetType().Name);
            return null;
        }
    }

    private bool Fits(StorageSpace[] space, long[] requested)
    {
        for (int area = 0; area < AreaCount; area++)
        {
            if (requested[area] == 0)
            {
                continue;
            }

            long neededBytes = 0;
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

    private void Release(long[] amounts)
    {
        lock (_gate)
        {
            for (int area = 0; area < AreaCount; area++)
            {
                _reservedByArea[area] -= amounts[area];
            }
        }
    }

    // Released exactly once, however often it is disposed. Dispose it only after the bytes it
    // covers were moved, deleted, or deliberately kept.
    public sealed class Reservation : IDisposable
    {
        private readonly long[] _amounts;
        private StorageCapacityGuard? _guard;

        internal Reservation(StorageCapacityGuard guard, long[] amounts)
        {
            _guard = guard;
            _amounts = amounts;
        }

        public void Dispose() => Interlocked.Exchange(ref _guard, null)?.Release(_amounts);
    }
}
