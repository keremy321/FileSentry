using FileSentry.Api.Contracts.Files;

namespace FileSentry.Api.Application.Files;

public sealed record FileListPage(
    IReadOnlyList<FileMetadataResponse> Files,
    FileListCursor? NextCursor);
