using Npgsql;

namespace FileSentry.Api.Application.Storage;

// What the database says about its storage: the ID, and when the markers were created or accepted last.
// Every acceptance changes the time, so a running API and an old code notice it.
public sealed record StorageInstallation(Guid Id, DateTimeOffset MarkersCreatedAtUtc)
{
    // Short, because file operations go on until StorageUseLock notices that the database does not answer.
    private const int CommandTimeoutSeconds = 10;

    // Null if there is no ID, or if its markers were not all created yet. Without Entity Framework, because
    // the start of the API waits for this, and the first query would build the model.
    public static async Task<StorageInstallation?> ReadAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT "InstallationId", "MarkersCreatedAtUtc" FROM "StorageIdentities"
            WHERE "MarkersCreatedAtUtc" IS NOT NULL
            """,
            connection)
        {
            CommandTimeout = CommandTimeoutSeconds
        };
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StorageInstallation(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }
}
