using FileSentry.Api.Application.Files;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Application.Storage;

// The command of the operator that checks the stored files with the rules for new uploads, because an older version may
// have accepted them with weaker rules. It only reads, and it needs neither the database nor ClamAV.
public sealed class DocumentCheckCommand(StoragePathProvider storagePaths, FileFormatValidator validator)
{
    public const string CommandArgument = "--check-documents";

    private const int Succeeded = 0;
    private const int Found = 1;
    private const int Incomplete = 2;

    // Returns the exit code. The output lists the files with a problem by area and storage name.
    public async Task<int> RunAsync(TextWriter output, CancellationToken cancellationToken)
    {
        int documents = 0;
        int invalid = 0;
        int unread = 0;
        // Quarantine too, because a file that waits for its scan can still become clean. It comes first: a file only moves
        // from quarantine to clean storage, so none is missed if that happens during the check.
        foreach (StorageArea area in new[] { StorageArea.Quarantine, StorageArea.Clean })
        {
            string root = storagePaths.GetAreaPath(area);
            string areaName = area.ToString().ToLowerInvariant();
            try
            {
                foreach (StorageEntry entry in StorageInspector.EnumerateEntries(
                    root,
                    name => StoragePathProvider.TryParseStorageName(name.ToString(), out _)))
                {
                    switch (await CheckAsync(Path.Combine(root, entry.Name), cancellationToken))
                    {
                        case CheckResult.Valid:
                            documents++;
                            break;
                        case CheckResult.Invalid:
                            documents++;
                            invalid++;
                            await output.WriteLineAsync($"{areaName}/{entry.Name}: not a valid document");
                            break;
                        case CheckResult.Unreadable:
                            unread++;
                            await output.WriteLineAsync($"{areaName}/{entry.Name}: not readable");
                            break;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                unread++;
                await output.WriteLineAsync($"{areaName}: the directory is not readable");
            }
        }

        await output.WriteLineAsync($"Checked files: {documents}");
        await output.WriteLineAsync($"Files with a problem: {invalid}");
        await output.WriteLineAsync($"Files that could not be checked: {unread}");
        return unread > 0 ? Incomplete : invalid > 0 ? Found : Succeeded;
    }

    internal enum CheckResult
    {
        Valid,
        Invalid,
        Unreadable,

        // Deleted, or moved to clean storage, since it was listed.
        Gone
    }

    private async Task<CheckResult> CheckAsync(string path, CancellationToken cancellationToken)
    {
        StoredFileStatus status = StoredFileOpener.TryOpenRead(
            path, expectedSizeBytes: null, bufferSize: 0, out FileStream? content);
        if (content is null)
        {
            return status == StoredFileStatus.Missing ? CheckResult.Gone : CheckResult.Unreadable;
        }

        await using (content)
        {
            return await CheckAsync(content, cancellationToken);
        }
    }

    internal async Task<CheckResult> CheckAsync(FileStream content, CancellationToken cancellationToken)
    {
        try
        {
            return (await validator.ValidateAsync(content, cancellationToken)).IsStructurallyValid
                ? CheckResult.Valid
                : CheckResult.Invalid;
        }
        catch (IOException)
        {
            return CheckResult.Unreadable;
        }
    }
}
