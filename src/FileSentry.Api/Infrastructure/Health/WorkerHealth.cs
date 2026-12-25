using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Health;

// The heartbeats of both background workers. docs/metrics.md explains the limits. Readiness never uses
// them.
public sealed class WorkerHealth(
    IOptions<ClamAvOptions> clamAvOptions,
    IOptions<StorageMaintenanceOptions> maintenanceOptions,
    TimeProvider timeProvider)
{
    // For the work of the scanner that has no time limit as a whole: up to eight database commands, which
    // may take 30 seconds each, and copying and flushing one file on a slow disk.
    public static readonly TimeSpan DatabaseAndStorageAllowance = TimeSpan.FromMinutes(5);

    // A maintenance run checks its time limit only between two steps. A step can list a whole area.
    public static readonly TimeSpan MaintenanceStepAllowance = TimeSpan.FromMinutes(30);

    public WorkerHeartbeat Scanner { get; } = new(
        "scanner",
        TimeSpan.FromSeconds(clamAvOptions.Value.ScanTimeoutSeconds + clamAvOptions.Value.TimeoutSeconds)
            + DatabaseAndStorageAllowance,
        timeProvider);

    public WorkerHeartbeat Maintenance { get; } = new(
        "maintenance",
        maintenanceOptions.Value.RunTimeLimit + MaintenanceStepAllowance,
        timeProvider);
}
