using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.Api.Application.Storage;

// Every API process holds a shared advisory lock on a connection of its own while it runs. The command
// --accept-storage takes the same lock exclusively, so it cannot run at the same time.
//
// PostgreSQL ends the lock with the connection, so the connection is checked regularly and the lock is
// taken again. The database can be another one then, for example after a restore, so the ID is compared too.
//
// It takes the connection from Entity Framework, for its configured pool, but sends its own commands. The
// start waits for this, and the first query of Entity Framework would build the model, which takes longer.
public sealed class StorageUseLock(
    IServiceScopeFactory scopeFactory,
    StorageIdentityGate gate,
    RepeatedWarningFilter warningFilter,
    TimeProvider timeProvider,
    ILogger<StorageUseLock> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    private IServiceScope? _scope;

    // Throws a StorageIdentityException if the command is running. Returns the ID of the installation, or
    // null if there is none or if its markers were not all created yet.
    public async Task<Guid?> AcquireAsync(CancellationToken cancellationToken)
    {
        IServiceScope scope = scopeFactory.CreateScope();
        try
        {
            NpgsqlConnection connection = GetConnection(scope);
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

            await using var readId = new NpgsqlCommand(
                """SELECT "InstallationId" FROM "StorageIdentities" WHERE "MarkersCreatedAtUtc" IS NOT NULL""",
                connection);
            Guid? installationId = await readId.ExecuteScalarAsync(cancellationToken) as Guid?;
            _scope = scope;
            return installationId;
        }
        catch
        {
            scope.Dispose();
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
        using IServiceScope? scope = Interlocked.Exchange(ref _scope, null);
        if (scope is null)
        {
            return;
        }

        try
        {
            // Explicit, because a pooled connection keeps a session lock.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock_shared($1)", GetConnection(scope))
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
                await Task.Delay(CheckInterval, timeProvider, stoppingToken);
                if (_scope is null)
                {
                    gate.Compare(await AcquireAsync(stoppingToken));
                }
                else
                {
                    await using var check = new NpgsqlCommand("SELECT 1", GetConnection(_scope));
                    await check.ExecuteNonQueryAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.Log(
                    warningFilter.GetLevel("storage-use-lock", LogLevel.Warning, LogLevel.Debug),
                    "The lock that shows that this API uses the storage was lost ({ExceptionType}). It is taken again when the database answers.",
                    exception.GetType().Name);
                Interlocked.Exchange(ref _scope, null)?.Dispose();
            }
        }
    }

    private static NpgsqlConnection GetConnection(IServiceScope scope) =>
        (NpgsqlConnection)scope.ServiceProvider.GetRequiredService<FileSentryDbContext>().Database.GetDbConnection();
}
