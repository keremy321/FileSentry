namespace FileSentry.Api.Application.Scanning;

// Tells the scanner worker of this process that an upload was committed, so that it need not look
// into the database all the time. Only a hint: the worker also looks regularly without it. Any
// number of signals is one signal, and the caller never waits.
public sealed class ScanWakeUpSignal(TimeProvider timeProvider)
{
    private TaskCompletionSource _signal = CreateSignal();

    // Call it after the commit. Before it, the worker could look too early and not find the file.
    public void Set() => Volatile.Read(ref _signal).TrySetResult();

    // For the one worker of this process. Ends at the first signal since the last one that ended a
    // wait, also if it came before this call, or after the timeout. Timers ignore a part of a
    // millisecond, so it is rounded up: ending too early would repeat the wait in a fast loop.
    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task signal = _signal.Task;
        await signal
            .WaitAsync(
                TimeSpan.FromMilliseconds(Math.Ceiling(timeout.TotalMilliseconds)),
                timeProvider,
                cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellationToken.ThrowIfCancellationRequested();
        if (signal.IsCompleted)
        {
            // The caller looks into the database after this, so it also finds the file of a signal
            // that is set right now and still ends up in the old one.
            Interlocked.Exchange(ref _signal, CreateSignal());
        }
    }

    // The worker must not continue on the thread of the upload.
    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
