using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FileSentry.IntegrationTests;

internal sealed class CollectingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();
    private readonly ConcurrentQueue<(string Category, Exception Exception)> _exceptions = new();

    public IReadOnlyCollection<string> Messages => _messages.ToArray();

    // Exception objects attached to log entries; real providers render their messages and
    // stack traces, so they must not carry storage paths or other sensitive details.
    public IReadOnlyCollection<(string Category, Exception Exception)> Exceptions => _exceptions.ToArray();

    public ILogger CreateLogger(string categoryName) =>
        new CollectingLogger(categoryName, _messages, _exceptions);

    public void Dispose()
    {
    }

    private sealed class CollectingLogger(
        string categoryName,
        ConcurrentQueue<string> messages,
        ConcurrentQueue<(string Category, Exception Exception)> exceptions) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            messages.Enqueue(formatter(state, exception));
            if (exception is not null)
            {
                exceptions.Enqueue((categoryName, exception));
            }
        }
    }
}
