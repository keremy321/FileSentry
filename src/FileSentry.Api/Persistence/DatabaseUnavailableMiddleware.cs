using System.Globalization;
using FileSentry.Api.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FileSentry.Api.Persistence;

// Gives a request that could not use the database an answer with an error code. Uploads that passed
// authentication have their own answer in the controller.
public sealed class DatabaseUnavailableMiddleware(
    RequestDelegate next,
    RepeatedWarningFilter warningFilter,
    ILogger<DatabaseUnavailableMiddleware> logger)
{
    public const string ErrorCode = "DATABASE_UNAVAILABLE";
    public const int RetryAfterSeconds = 30;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception exception) when (
            IsUnavailable(exception)
            && !context.RequestAborted.IsCancellationRequested
            && !context.Response.HasStarted)
        {
            await RejectAsync(context, exception, warningFilter, logger);
        }
    }

    // Only failures that can end by themselves, such as a lost connection or a database that starts. Not
    // errors in a query or in the configuration, which stay unexpected errors.
    public static bool IsUnavailable(Exception exception) => exception switch
    {
        NpgsqlException databaseException => databaseException.IsTransient,
        TimeoutException => true,
        // Entity Framework wraps the others in these.
        InvalidOperationException or DbUpdateException => exception.InnerException is Exception inner
            && IsUnavailable(inner),
        _ => false
    };

    public static Task RejectAsync(
        HttpContext context,
        Exception exception,
        RepeatedWarningFilter warningFilter,
        ILogger logger)
    {
        // Anyone can send many such requests. The message of the exception can name the database host.
        logger.Log(
            warningFilter.GetLevel("database-unavailable", LogLevel.Error, LogLevel.Debug),
            "A request was rejected because the database is not available ({ExceptionType}). ErrorCode={ErrorCode} CorrelationId={CorrelationId}",
            exception.GetType().Name,
            ErrorCode,
            context.TraceIdentifier);
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Database is not available",
                detail: "The request could not be completed. Try again later.",
                instance: context.Request.Path,
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCode })
            .ExecuteAsync(context);
    }
}
