using FileSentry.Api.Domain.Storage;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FileSentry.Api.Application.Storage;

// Every API process holds a shared advisory lock on a connection of its own while it runs. The command
// --accept-storage takes the same lock exclusively, so it cannot run at the same time.
//
// PostgreSQL ends the lock with the connection, so the connection is checked regularly and the lock is
// taken again. The database can be another one then, for example after a restore, so the ID is compared too.
public sealed class StorageUseLock(
    IServiceScopeFactory scopeFactory,
    StorageIdentityGate gate,
    RepeatedWarningFilter warningFilter,
    TimeProvider timeProvider,
    ILogger<StorageUseLock> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    private IServiceScope? _scope;

    // Throws a StorageIdentityException if the command is running.
    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        IServiceScope scope = scopeFactory.CreateScope();
        try
        {
            FileSentryDbContext dbContext = GetDatabase(scope);
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
            long key = StorageLockKeys.StorageUseKey;
            if (!await dbContext.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_lock_shared({key}) AS \"Value\"")
                .SingleAsync(cancellationToken))
            {
                throw StorageIdentityException.Uncertain(
                    $"The command {StorageAcceptCommand.CommandArgument} is running");
            }

            _scope = scope;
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
        if (Interlocked.Exchange(ref _scope, null) is not IServiceScope scope)
        {
            return;
        }

        using IServiceScope released = scope;
        try
        {
            // Explicit, because a pooled connection keeps a session lock.
            long key = StorageLockKeys.StorageUseKey;
            await GetDatabase(scope).Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_unlock_shared({key})", cancellationToken);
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
                    await AcquireAsync(stoppingToken);
                    await CompareIdentityAsync(GetDatabase(_scope!), stoppingToken);
                }
                else
                {
                    await GetDatabase(_scope).Database.ExecuteSqlAsync($"SELECT 1", stoppingToken);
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

    private async Task CompareIdentityAsync(FileSentryDbContext dbContext, CancellationToken cancellationToken)
    {
        StorageIdentity? identity = await dbContext.StorageIdentities
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        gate.Compare(identity?.InstallationId);
    }

    private static FileSentryDbContext GetDatabase(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();
}
