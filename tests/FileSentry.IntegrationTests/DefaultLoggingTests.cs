using System.Collections.Concurrent;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FileSentry.IntegrationTests;

// The scanner polls the database every second, so logging each command would fill the disk.
[Collection(AuthenticationApiCollection.Name)]
public sealed class DefaultLoggingTests(AuthenticationApiFactory factory)
{
    [Fact]
    public async Task DatabaseCommands_AreLoggedOnlyWhenTheyFail()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using WebApplicationFactory<Program> host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(
                new CallbackLoggerProvider((level, message) => messages.Enqueue((level, message))))));
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FileSentryDbContext>();

        await dbContext.Database.ExecuteSqlRawAsync("SELECT 'succeeding command'");
        await Assert.ThrowsAsync<PostgresException>(
            () => dbContext.Database.ExecuteSqlRawAsync("SELECT failing_command"));

        Assert.DoesNotContain(messages, entry =>
            entry.Message.Contains("succeeding command", StringComparison.Ordinal));
        Assert.Contains(messages, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("failing_command", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FileSentry.Api.Application.Scanning.FileScanWorkflowService")]
    [InlineData("FileSentry.Api.Application.Storage.StorageMaintenanceRunner")]
    [InlineData("Microsoft.Hosting.Lifetime")]
    public void ApplicationMessages_AreLogged(string category)
    {
        ILogger logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);

        Assert.True(logger.IsEnabled(LogLevel.Information));
    }
}
