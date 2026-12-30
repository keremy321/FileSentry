using System.Data.Common;
using System.Diagnostics;
using System.Net;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FileSentry.IntegrationTests;

// Anyone can call the health endpoints, so many requests must not become much work for PostgreSQL and ClamAV.
[Collection(StorageMaintenanceCollection.Name)]
public sealed class ReadinessTests(AuthenticationApiFactory factory) : IAsyncLifetime
{
    private readonly FakeClamd _clamd = new();
    private readonly DatabaseCounter _database = new();

    public Task InitializeAsync()
    {
        _clamd.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _clamd.DisposeAsync();

    [Fact]
    public async Task ManyParallelRequests_CauseOneCheckPerSecond()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = host.CreateClient();
        await WaitUntilQuietAsync();
        (int connections, int queries, int pings) = (_database.Connections, _database.Commands, _clamd.Connections);
        long started = Stopwatch.GetTimestamp();
        int requests = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 50),
            async (_, cancellationToken) =>
            {
                while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
                {
                    using HttpResponseMessage response = await client.GetAsync("/health/ready", cancellationToken);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Interlocked.Increment(ref requests);
                }
            });
        int possibleChecks = 1 + (int)(Stopwatch.GetElapsedTime(started) / SharedReadiness.ResultLifetime);

        Assert.True(requests > 100, $"Only {requests} requests.");
        Assert.InRange(_clamd.Connections - pings, 1, possibleChecks);
        Assert.InRange(_database.Connections - connections, 1, possibleChecks);
        Assert.InRange(_database.Commands - queries, 0, possibleChecks);
    }

    [Fact]
    public async Task Answer_IsTheSameAsBefore_AndLivenessDoesNoWork()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = host.CreateClient();
        using HttpResponseMessage ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", ready.Content.Headers.ContentType!.ToString());
        Assert.Equal("no-store, no-cache", ready.Headers.CacheControl!.ToString());
        Assert.Equal("no-cache", ready.Headers.Pragma.ToString());
        Assert.Equal("Thu, 01 Jan 1970 00:00:00 GMT", ready.Content.Headers.GetValues("Expires").Single());

        await WaitUntilQuietAsync();
        (int connections, int commands, int pings) = (_database.Connections, _database.Commands, _clamd.Connections);
        for (int request = 0; request < 20; request++)
        {
            using HttpResponseMessage live = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }

        Assert.Equal(
            (connections, commands, pings),
            (_database.Connections, _database.Commands, _clamd.Connections));
    }

    [Fact]
    public async Task FailureAndRepair_ShowWithinSeconds()
    {
        await using WebApplicationFactory<Program> host = CreateHost();
        using HttpClient client = host.CreateClient();
        await AssertChangesToAsync(HttpStatusCode.OK);

        await _clamd.StopAsync();
        await AssertChangesToAsync(HttpStatusCode.ServiceUnavailable);
        _clamd.Start();
        await AssertChangesToAsync(HttpStatusCode.OK);
        _clamd.Silent = true;
        await AssertChangesToAsync(HttpStatusCode.ServiceUnavailable);

        async Task AssertChangesToAsync(HttpStatusCode expected)
        {
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                using HttpResponseMessage response = await client.GetAsync("/health/ready");
                if (response.StatusCode == expected)
                {
                    break;
                }

                await Task.Delay(100);
            }

            Assert.InRange(
                Stopwatch.GetElapsedTime(started),
                TimeSpan.Zero,
                SharedReadiness.TimeLimit + SharedReadiness.ResultLifetime + TimeSpan.FromSeconds(2));
        }
    }

    // The checks before it started, such as those of a request that a test did not wait for.
    private static Task WaitUntilQuietAsync() => Task.Delay(SharedReadiness.ResultLifetime * 1.2);

    private WebApplicationFactory<Program> CreateHost() => factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, target) => target.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClamAV:Port"] = _clamd.Port.ToString(),
            // Longer than the time limit of the readiness checks.
            ["ClamAV:TimeoutSeconds"] = "30"
        }));
        builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<FileSentryDbContext>(options =>
                options.AddInterceptors(_database, _database.CommandCounter)));
    });

    private sealed class DatabaseCounter : DbConnectionInterceptor
    {
        private int _connections;

        public int Connections => Volatile.Read(ref _connections);

        public int Commands => CommandCounter.Count;

        public Counter CommandCounter { get; } = new();

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _connections);
            return ValueTask.FromResult(result);
        }

        public sealed class Counter : DbCommandInterceptor
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
            {
                Interlocked.Increment(ref _count);
                return result;
            }
        }
    }
}
