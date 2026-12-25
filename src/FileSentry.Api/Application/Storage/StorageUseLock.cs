using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FileSentry.Api.Application.Storage;

// Every API process holds a shared advisory lock on a connection of its own while it runs. The command
// --accept-storage takes the same lock exclusively, so it cannot run at the same time.
//
// PostgreSQL ends the lock with the connection, so the connection is checked regularly and the lock is
// taken again. Until then the gate is closed. Each check also compares what the database says about its
// storage: it can have been restored, or the command can have accepted other storage meanwhile.
//
// The connection is from the pool that Entity Framework uses, but not from Entity Framework itself. That would
// build its model, also only for a connection, and the start of the API waits for this.
public sealed class StorageUseLock(
    IOptions<PostgreSqlOptions> options,
    StorageIdentityGate gate,
    RepeatedWarningFilter warningFilter,
    TimeProvider timeProvider,
    ILogger<StorageUseLock> logger,
    NpgsqlDataSource? dataSource = null) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    private NpgsqlConnection? _connection;

    // Throws a StorageIdentityException if the command is running. See StorageInstallation for
    // the result.
    public async Task<StorageInstallation?> AcquireAsync(CancellationToken cancellationToken)
    {
        // The data source is registered only if metrics are on.
        NpgsqlConnection connection = dataSource?.CreateConnection()
            ?? new NpgsqlConnection(options.Value.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var takeLock = new NpgsqlCommand("SELECT pg_try_advisory_lock_shared($1)", connection)
            {
                Parameters = { new() { Value = StorageLockKeys.StorageUseKey } }
            };
            if (await takeLock.ExecuteScalarAsync(cancellationToken) is not true)
            {
                throw StorageIdentityException.Uncertain(
                    $"The command {StorageAcceptCommand.CommandArgument} is running");
            }

            StorageInstallation? installation = await StorageInstallation.ReadAsync(connection, cancellationToken);
            _connection = connection;
            return installation;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // After the time limit of the host, the loop can still use the connection.
        if (ExecuteTask is not { IsCompleted: false })
        {
            await ReleaseAsync(cancellationToken);
        }
    }

    // Also for a start that was refused. The host can stop a service twice.
    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlConnection? connection = Interlocked.Exchange(ref _connection, null);
        if (connection is null)
        {
            return;
        }

        try
        {
            // Explicit, because a pooled connection keeps a session lock.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock_shared($1)", connection)
            {
                Parameters = { new() { Value = StorageLockKeys.StorageUseKey } }
            };
            await release.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException || StorageIdentityException.IsDatabaseFailure(exception))
        {
            // The lock ends with the connection.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_connection is null ? RetryInterval : CheckInterval, timeProvider, stoppingToken);
                gate.Reopen(_connection is null
                    ? await AcquireAsync(stoppingToken)
                    : await StorageInstallation.ReadAsync(_connection, stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                gate.CloseUntilLocked();
                logger.Log(
                    warningFilter.GetLevel("storage-use-lock", LogLevel.Warning, LogLevel.Debug),
                    "The lock that shows that this API uses the storage was lost ({ExceptionType}). File operations and maintenance are stopped until it is taken again.",
                    exception.GetType().Name);
                Interlocked.Exchange(ref _connection, null)?.Dispose();
            }
        }
    }
}
