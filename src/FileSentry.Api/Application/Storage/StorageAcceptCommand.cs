using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Correlation;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Storage;

// The one-time command of the operator that accepts storage on purpose, for example an empty volume after
// the old one was lost. Without a code it only shows the differences and the code. With the code it writes
// the markers. It never touches a stored file or a file record.
//
// The code is derived from the installation and from the differences, so a code for another installation
// or for an earlier situation is refused. It also depends on the last acceptance, so each code works once.
public sealed class StorageAcceptCommand(
    FileSentryDbContext dbContext,
    StorageIdentityReader reader,
    StoragePathProvider storagePaths,
    AuditEventWriter auditWriter,
    IOptions<StorageMaintenanceOptions> maintenance,
    TimeProvider timeProvider,
    StorageDisk? storageDisk = null)
{
    public const string CommandArgument = "--accept-storage";

    private const int Succeeded = 0;
    private const int Refused = 1;

    // Returns the exit code. The output is for the operator and has no path and no ID.
    public async Task<int> RunAsync(string? code, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            reader.EnsureSeparateAreas();
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                // Both locks end with the process. The first one is held by every running API.
                if (!await TryLockAsync(StorageLockKeys.StorageUseKey, cancellationToken)
                    || !await TryLockAsync(StorageLockKeys.StorageIdentityKey, cancellationToken))
                {
                    return Refuse(output, "The API or another run of this command is using the storage. Stop the API first.");
                }

                return await RunLockedAsync(code, output, cancellationToken);
            }
            finally
            {
                await dbContext.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock_all()", CancellationToken.None);
                await dbContext.Database.CloseConnectionAsync();
            }
        }
        catch (Exception exception) when (StorageIdentityException.IsDatabaseFailure(exception))
        {
            return Refuse(
                output,
                $"The database could not be used ({exception.GetType().Name}). Check that PostgreSQL is running and that the migrations were applied.");
        }
        catch (InvalidOperationException exception)
        {
            // The areas are not separate, or one cannot be read. These messages are written here.
            return Refuse(output, exception.Message);
        }
    }

    private async Task<int> RunLockedAsync(string? code, TextWriter output, CancellationToken cancellationToken)
    {
        StorageIdentity? identity = await reader.ReadIdentityAsync(cancellationToken);
        IReadOnlyList<StorageAreaIdentity> areas = await reader.EvaluateAsync(identity, cancellationToken);
        await DescribeAsync(areas, output, cancellationToken);
        if (areas.All(area => area.Result is StorageIdentityResult.Matches or StorageIdentityResult.CreateMarker))
        {
            output.WriteLine("There is nothing to accept. Start the API normally. Nothing was changed.");
            return Succeeded;
        }

        StorageArea[] accepted =
            [.. areas.Where(area => area.Result != StorageIdentityResult.Matches).Select(area => area.Area)];
        string expectedCode = await CreateCodeAsync(identity, areas, cancellationToken);
        if (code is null)
        {
            output.WriteLine(
                $"""

                Accepting writes a new marker to: {string.Join(", ", accepted)}. It changes no stored file and no
                file record. Files that are not there stay missing, and the marker of another installation is replaced.

                Do not accept storage if the right volume or a backup still exists. Mount or restore it instead.
                Nothing was changed. To accept this storage for this installation, run:

                    {CommandArgument} {expectedCode}
                """);
            return Refused;
        }

        if (!string.Equals(code, expectedCode, StringComparison.Ordinal))
        {
            return Refuse(output, $"The code is not the one for this installation and these differences. Run {CommandArgument} without a code to see them.");
        }

        if (maintenance.Value.Mode != StorageMaintenanceMode.ReportOnly)
        {
            return Refuse(output, "Storage maintenance is set to Enforce, and could delete files that this database does not know. Set it to ReportOnly first.");
        }

        return await AcceptAsync(identity, accepted, output, cancellationToken);
    }

    // The audit entry comes first, so no marker is written without one. A crash leaves some markers
    // unwritten, and the command can run again. For an ID that already had its markers this stays noted,
    // so that no start creates a missing one by itself. Its new time is stored before any marker, so an API
    // that lost its lock and still runs never takes the accepted storage for its own.
    private async Task<int> AcceptAsync(
        StorageIdentity? identity,
        IReadOnlyList<StorageArea> accepted,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        if (identity is null)
        {
            identity = new StorageIdentity
            {
                InstallationId = Guid.NewGuid(),
                CreatedAtUtc = timeProvider.GetUtcNow()
            };
            dbContext.StorageIdentities.Add(identity);
        }
        else if (identity.MarkersCreatedAtUtc is not null)
        {
            identity.MarkersCreatedAtUtc = timeProvider.GetUtcNow();
        }

        auditWriter.Add(AuditEventType.StorageAccepted, CorrelationIdPolicy.Create());
        await dbContext.SaveChangesAsync(cancellationToken);
        foreach (StorageArea area in accepted)
        {
            string path = storagePaths.GetAreaPath(area);
            try
            {
                StorageMarker.Replace(path, area, identity.InstallationId, storageDisk ?? StorageDisk.Default);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Filesystem exceptions carry storage paths.
                return Refuse(output, $"The marker of {area} could not be written ({exception.GetType().Name}, error {exception.HResult}). Repair the volume and run the command again.");
            }

            if (StorageMarker.Read(path, area, identity.InstallationId) != StorageMarkerStatus.Matches)
            {
                return Refuse(output, $"The marker of {area} could not be read back. Repair the volume and run the command again.");
            }
        }

        identity.MarkersCreatedAtUtc ??= timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);
        output.WriteLine($"Accepted: {string.Join(", ", accepted)}. Start the API with maintenance in ReportOnly and read its report.");
        return Succeeded;
    }

    private async Task DescribeAsync(
        IReadOnlyList<StorageAreaIdentity> areas,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        int stored = await dbContext.FileRecords.CountAsync(
            record => record.StorageState != FileStorageState.Deleted, cancellationToken);
        output.WriteLine($"This database lists {stored} stored files.");
        foreach (StorageAreaIdentity area in areas)
        {
            string marker = (area.Marker, area.Result) switch
            {
                (StorageMarkerStatus.Matches, _) => "belongs to this installation",
                (StorageMarkerStatus.Foreign, _) => "has the marker of another installation or area",
                (StorageMarkerStatus.Missing, StorageIdentityResult.CreateMarker) => "has no marker yet, and the next start creates it",
                (StorageMarkerStatus.Missing, _) => "has no marker",
                _ => "has a marker that is damaged or cannot be read"
            };
            string files = area.Marker == StorageMarkerStatus.Matches
                ? string.Empty
                : await reader.FindStoredFilesAsync(area.Area, cancellationToken) switch
                {
                    StoredFileEvidence.Found => " At least one listed file is there.",
                    StoredFileEvidence.NoneFound =>
                        $" None of the listed files is there (up to {StorageIdentityReader.MaximumCheckedFiles} were checked).",
                    StoredFileEvidence.Unreadable => " Listed files could not be checked.",
                    _ => " The database lists no files for it."
                };
            output.WriteLine($"- {area.Area} {marker}.{files}");
        }
    }

    private async Task<string> CreateCodeAsync(
        StorageIdentity? identity,
        IReadOnlyList<StorageAreaIdentity> areas,
        CancellationToken cancellationToken)
    {
        // Without an ID, an account identifies the installation. Its ID is random too.
        Guid installation = identity?.InstallationId
            ?? await dbContext.Users.OrderBy(user => user.Id).Select(user => user.Id).FirstOrDefaultAsync(cancellationToken);
        var situation = new StringBuilder(
            $"{identity is null}|{installation:N}|{identity?.MarkersCreatedAtUtc?.UtcTicks}");
        foreach (StorageAreaIdentity area in areas)
        {
            byte[] marker = StorageMarker.ReadContent(storagePaths.GetAreaPath(area.Area)).Content ?? [];
            situation.Append($"|{area.Area}|{area.Marker}|{Convert.ToHexString(marker)}");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(situation.ToString())))[..8];
    }

    private Task<bool> TryLockAsync(long key, CancellationToken cancellationToken) => dbContext.Database
        .SqlQuery<bool>($"SELECT pg_try_advisory_lock({key}) AS \"Value\"")
        .SingleAsync(cancellationToken);

    private static int Refuse(TextWriter output, string message)
    {
        output.WriteLine(message);
        return Refused;
    }
}
