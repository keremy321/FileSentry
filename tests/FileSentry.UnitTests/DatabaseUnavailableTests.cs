using System.Net.Sockets;
using FileSentry.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.UnitTests;

public sealed class DatabaseUnavailableTests
{
    [Fact]
    public void LostConnections_AreUnavailable()
    {
        var lost = new NpgsqlException("lost", new IOException());

        Assert.All(
            new Exception[]
            {
                lost,
                new NpgsqlException("no answer", new TimeoutException()),
                new NpgsqlException("refused", new SocketException()),
                new TimeoutException(),
                new InvalidOperationException("transient", lost),
                new DbUpdateException("save", lost),
                new InvalidOperationException("transient", new DbUpdateException("save", lost))
            },
            exception => Assert.True(DatabaseUnavailableMiddleware.IsUnavailable(exception)));
    }

    [Theory]
    [InlineData("57P01", true)] // stopped by an administrator
    [InlineData("57P03", true)] // starting
    [InlineData("53300", true)] // too many connections
    [InlineData("42P01", false)] // unknown table
    [InlineData("42601", false)] // syntax error
    [InlineData("23505", false)] // unique constraint
    [InlineData("28P01", false)] // wrong password
    public void ErrorsOfPostgreSql_AreUnavailableOnlyIfTheyCanEnd(string sqlState, bool expected)
    {
        var exception = new PostgresException("error", "FATAL", "FATAL", sqlState);

        Assert.Equal(expected, DatabaseUnavailableMiddleware.IsUnavailable(exception));
        Assert.Equal(expected, DatabaseUnavailableMiddleware.IsUnavailable(new DbUpdateException("save", exception)));
    }

    [Fact]
    public void OtherErrors_StayUnexpected() => Assert.All(
        new Exception[]
        {
            new InvalidOperationException(),
            new InvalidOperationException("other", new IOException()),
            new DbUpdateException(),
            new IOException(),
            new SocketException(),
            new NullReferenceException(),
            new OperationCanceledException("canceled", new TimeoutException()),
            new NpgsqlException("other")
        },
        exception => Assert.False(DatabaseUnavailableMiddleware.IsUnavailable(exception)));
}
