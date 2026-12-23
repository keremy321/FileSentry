using System.Reflection;
using FileSentry.Client;

namespace FileSentry.UnitTests;

// Guards consumers that were written before paging and storage usage existed.
public sealed class ClientCompatibilityTests
{
    [Fact]
    public async Task ImplementationOfOriginalInterface_CompilesAndWorksUnchanged()
    {
        IFileSentryClient client = new OriginalInterfaceImplementation();

        Assert.Empty(await client.ListFilesAsync());
        Assert.False(client is IFileSentryStorageClient);
    }

    [Fact]
    public void OriginalInterface_HasNoNewMembers()
    {
        string[] members = [.. typeof(IFileSentryClient)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(member => member.ToString()!)
            .Order(StringComparer.Ordinal)];

        Assert.Equal(
            [
                "System.Threading.Tasks.Task DeleteAsync(System.Guid, System.Threading.CancellationToken)",
                "System.Threading.Tasks.Task`1[FileSentry.Client.FileMetadata] GetFileAsync(System.Guid, System.Threading.CancellationToken)",
                "System.Threading.Tasks.Task`1[FileSentry.Client.FileMetadata] WaitForScanAsync(System.Guid, System.Threading.CancellationToken)",
                "System.Threading.Tasks.Task`1[FileSentry.Client.FileUpload] UploadAsync(System.IO.Stream, System.String, System.Threading.CancellationToken)",
                "System.Threading.Tasks.Task`1[System.Collections.Generic.IReadOnlyList`1[FileSentry.Client.FileMetadata]] ListFilesAsync(System.Threading.CancellationToken)",
                "System.Threading.Tasks.Task`1[System.IO.Stream] DownloadAsync(System.Guid, System.Threading.CancellationToken)"
            ],
            members);
        Assert.Empty(typeof(IFileSentryClient).GetInterfaces());
    }

    // Written against IFileSentryClient as it was before issue #28. Do not add members: if this
    // class stops compiling, existing consumers and their test doubles stop compiling too.
    private sealed class OriginalInterfaceImplementation : IFileSentryClient
    {
        public Task<FileUpload> UploadAsync(
            Stream content,
            string fileName,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FileMetadata> GetFileAsync(
            Guid fileId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileMetadata>> ListFilesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FileMetadata>>([]);

        public Task<FileMetadata> WaitForScanAsync(
            Guid fileId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Stream> DownloadAsync(
            Guid fileId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(
            Guid fileId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
