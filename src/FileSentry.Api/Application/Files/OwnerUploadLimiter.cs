using System.Threading.RateLimiting;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Files;

// Limits the uploads one owner has in progress in this process. Each of them holds reserved
// storage capacity, so without this limit a single owner could reserve all of it.
public sealed class OwnerUploadLimiter(IOptions<UploadLimitOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _limiter =
        PartitionedRateLimiter.Create<Guid, Guid>(ownerId =>
            RateLimitPartition.GetConcurrencyLimiter(
                ownerId,
                _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = options.Value.MaximumConcurrentPerOwner,
                    QueueLimit = 0
                }));

    // Returns null at the limit. Disposing the lease frees the slot, once however often it is
    // disposed.
    public RateLimitLease? TryAcquire(Guid ownerId)
    {
        RateLimitLease lease = _limiter.AttemptAcquire(ownerId);
        if (lease.IsAcquired)
        {
            return lease;
        }

        lease.Dispose();
        return null;
    }

    public void Dispose() => _limiter.Dispose();
}
