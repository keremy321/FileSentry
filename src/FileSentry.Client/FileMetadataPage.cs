namespace FileSentry.Client;

/// <summary>Contains one page of owned file metadata.</summary>
/// <param name="Files">The files of this page, newest first.</param>
/// <param name="NextCursor">
/// The opaque cursor of the next page, or <see langword="null"/> on the last page.
/// </param>
public sealed record FileMetadataPage(
    IReadOnlyList<FileMetadata> Files,
    string? NextCursor);
