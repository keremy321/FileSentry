using System.Threading.RateLimiting;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

public sealed class UploadLimitTests
{
    [Fact]
    public void Defaults_AllowFiveConcurrentUploads_AndFiveMinutesPerBody()
    {
        var options = new UploadLimitOptions();

        Assert.Equal(5, options.MaximumConcurrentPerOwner);
        Assert.Equal(300, options.MaximumReceiveSeconds);
    }

    [Fact]
    public void OwnerLimit_CountsEachOwnerSeparately_AndFreesASlotExactlyOnce()
    {
        using var limiter = new OwnerUploadLimiter(
            Options.Create(new UploadLimitOptions { MaximumConcurrentPerOwner = 2 }));
        Guid owner = Guid.NewGuid();
        RateLimitLease first = limiter.TryAcquire(owner)!;
        using RateLimitLease? second = limiter.TryAcquire(owner);
        Assert.NotNull(second);
        Assert.Null(limiter.TryAcquire(owner));
        using RateLimitLease? other = limiter.TryAcquire(Guid.NewGuid());
        Assert.NotNull(other);

        first.Dispose();
        first.Dispose();

        using RateLimitLease? third = limiter.TryAcquire(owner);
        Assert.NotNull(third);
        Assert.Null(limiter.TryAcquire(owner));
    }

    [Fact]
    public void BacklogPlaces_AreNumbered_AndFreedExactlyOnce()
    {
        var guard = new ScanBacklogGuard();
        ScanBacklogGuard.Reservation first = guard.Reserve();
        using ScanBacklogGuard.Reservation second = guard.Reserve();
        Assert.Equal(1, first.Position);
        Assert.Equal(2, second.Position);

        first.Dispose();
        first.Dispose();

        Assert.Equal(1, guard.Reserved);
        using ScanBacklogGuard.Reservation third = guard.Reserve();
        Assert.Equal(2, third.Position);
    }

    [Fact]
    public void RepeatedWarnings_AreLetThroughOncePerInterval_ForEachCondition()
    {
        var time = new ManualTime();
        var filter = new RepeatedWarningFilter(time);
        LogLevel Next(string condition) => filter.GetLevel(condition, LogLevel.Warning, LogLevel.Debug);

        Assert.Equal(LogLevel.Warning, Next("a"));
        Assert.Equal(LogLevel.Debug, Next("a"));
        Assert.Equal(LogLevel.Warning, Next("b"));

        time.Now += RepeatedWarningFilter.Interval - TimeSpan.FromTicks(1);
        Assert.Equal(LogLevel.Debug, Next("a"));
        time.Now += TimeSpan.FromTicks(1);
        Assert.Equal(LogLevel.Warning, Next("a"));
        Assert.Equal(LogLevel.Debug, Next("a"));
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
