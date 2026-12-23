namespace FileSentry.Client;

/// <summary>
/// Provides paged file listing and storage usage for the configured service identity.
/// </summary>
/// <remarks>
/// <see cref="FileSentryClient"/> implements this interface alongside
/// <see cref="IFileSentryClient"/>. It is separate so that existing
/// <see cref="IFileSentryClient"/> implementations and test doubles keep working unchanged.
/// </remarks>
public interface IFileSentryStorageClient
{
    /// <summary>Lists one page of owned file metadata, newest first.</summary>
    /// <param name="limit">
    /// The largest number of files to return. It must be positive; the server rejects values
    /// above its maximum page size with the error code <c>INVALID_LIMIT</c>.
    /// </param>
    /// <param name="cursor">
    /// The <see cref="FileMetadataPage.NextCursor"/> of the previous page, or
    /// <see langword="null"/> for the first page.
    /// </param>
    /// <param name="cancellationToken">Cancels the HTTP operation.</param>
    /// <returns>The page and the cursor of the next page, when there is one.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The limit is not positive.</exception>
    /// <exception cref="ArgumentException">
    /// The cursor is empty, too long, or contains characters a cursor never has.
    /// </exception>
    Task<FileMetadataPage> ListFilesPageAsync(
        int limit,
        string? cursor = null,
        CancellationToken cancellationToken = default);

    /// <summary>Gets the current storage quota usage of the configured service identity.</summary>
    /// <param name="cancellationToken">Cancels the HTTP operation.</param>
    /// <returns>A usage snapshot. It does not reserve space for a later upload.</returns>
    Task<StorageUsage> GetStorageUsageAsync(
        CancellationToken cancellationToken = default);
}
