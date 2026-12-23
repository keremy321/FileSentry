using Microsoft.Extensions.Logging;

namespace FileSentry.IntegrationTests;

// Runs a callback inside the code that logs, so a test can inspect state at that exact point.
internal sealed class CallbackLoggerProvider(Action<LogLevel, string> onLog) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new CallbackLogger(onLog);

    public void Dispose()
    {
    }

    private sealed class CallbackLogger(Action<LogLevel, string> onLog) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            onLog(logLevel, formatter(state, exception));
    }
}
