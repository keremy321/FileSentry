using System.Collections.Concurrent;

namespace FileSentry.Api.Application.Files;

// In-process set of temp file names owned by uploads that are still running. Ingestion
// registers a name before its temp file is created and releases it only after that file has
// been moved or deleted, so temp retention never treats a live upload as abandoned, however
// long it waits on validation, locks, or commit resolution.
public sealed class ActiveUploadRegistry
{
    private readonly ConcurrentDictionary<string, byte> _activeTempNames =
        new(StringComparer.Ordinal);

    public Lease Register(string tempName)
    {
        ArgumentException.ThrowIfNullOrEmpty(tempName);
        if (!_activeTempNames.TryAdd(tempName, 0))
        {
            throw new InvalidOperationException("The temp upload name is already registered.");
        }

        return new Lease(this, tempName);
    }

    public bool IsActive(string tempName) => _activeTempNames.ContainsKey(tempName);

    public sealed class Lease : IDisposable
    {
        private ActiveUploadRegistry? _registry;
        private readonly string _tempName;

        internal Lease(ActiveUploadRegistry registry, string tempName)
        {
            _registry = registry;
            _tempName = tempName;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _registry, null)?._activeTempNames.TryRemove(_tempName, out _);
        }
    }
}
