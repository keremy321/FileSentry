namespace FileSentry.Api.Application.Quotas;

// Counts the uploads in progress in this process, because each of them can add one waiting file.
// This only avoids reading bodies that cannot be accepted anymore. The limit itself is enforced
// in PostgreSQL when an upload commits.
public sealed class ScanBacklogGuard
{
    private int _reserved;

    public int Reserved => Volatile.Read(ref _reserved);

    public Reservation Reserve() => new(this, Interlocked.Increment(ref _reserved));

    // Released exactly once, however often it is disposed.
    public sealed class Reservation : IDisposable
    {
        private ScanBacklogGuard? _guard;

        internal Reservation(ScanBacklogGuard guard, int position)
        {
            _guard = guard;
            Position = position;
        }

        // The uploads in progress when this one was added, including itself. Two uploads that
        // compete for the last place get different positions, so one of them is admitted.
        public int Position { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _guard, null) is { } guard)
            {
                Interlocked.Decrement(ref guard._reserved);
            }
        }
    }
}
