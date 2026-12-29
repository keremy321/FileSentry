using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Persistence;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Security;

// Whether the database can check a service key right now, for requests with a wrong one. They get the same
// answer as the right key while it cannot. Anyone can send wrong keys without a limit, so all of them share
// one query at a time and its result. It says nothing about a key, and never lets a request through.
public sealed class SharedDatabaseCheck(
    IServiceScopeFactory scopes,
    IOptions<ServiceAuthenticationOptions> options,
    TimeProvider timeProvider)
{
    public static readonly TimeSpan ResultLifetime = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private Task<Exception?>? _check;
    private long _completedTimestamp;

    // Null if the database answered. A caller that goes away only stops its own waiting.
    public Task<Exception?> GetFailureAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_check is null
                || (_check.IsCompleted && timeProvider.GetElapsedTime(_completedTimestamp) >= ResultLifetime))
            {
                _check = Task.Run(RunAsync, CancellationToken.None);
            }

            return _check.WaitAsync(cancellationToken);
        }
    }

    // The query of the right key, so both fail for the same reasons and after the same time limits.
    private async Task<Exception?> RunAsync()
    {
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await ServiceIdentityProvisioner.ExistsAsync(
                scope.ServiceProvider.GetRequiredService<FileSentryDbContext>(),
                options.Value.ServiceId,
                CancellationToken.None);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            // Read only after this task has ended.
            _completedTimestamp = timeProvider.GetTimestamp();
        }
    }
}
