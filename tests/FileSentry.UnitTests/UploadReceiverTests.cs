using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Application.Files;

namespace FileSentry.UnitTests;

// The part of an upload that does not depend on the mode. The integration tests cover it together with Full.
public sealed class UploadReceiverTests : IDisposable
{
    private const string Boundary = "test-boundary";
    private const string ContentType = "multipart/form-data; boundary=" + Boundary;
    private static readonly byte[] Pdf = "%PDF-1.7\n%%EOF\n"u8.ToArray();

    private readonly string _directory = Directory.CreateTempSubdirectory("filesentry-receiver-tests-").FullName;
    private readonly TimerClock _clock = new();

    // Without quarantine and without a database: a file that has no name anymore and stays open.
    [Fact]
    public async Task File_CanGoToAPrivateFileWithoutAName()
    {
        FileStream? file = null;
        ReceivedFile received = await ReceiveAsync(
            new MemoryStream(Body("cv.pdf", Pdf)),
            async (content, token) =>
            {
                string path = Path.Combine(_directory, "upload");
                file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
                File.Delete(path);
                return await UploadReceiver.CopyContentAsync(content, file, token);
            });

        await using (file)
        {
            Assert.Empty(Directory.GetFileSystemEntries(_directory));
            Assert.Equal(
                new ReceivedFile(
                    "cv.pdf",
                    SupportedFileFormat.Pdf,
                    "application/pdf",
                    new ReceivedContent(Pdf.Length, Convert.ToHexString(SHA256.HashData(Pdf)).ToLowerInvariant())),
                received);
            Assert.Equal(
                SupportedFileFormat.Pdf,
                await new FileFormatValidator().ValidateUploadAsync(file!, received.ExpectedFormat, default));
            file!.Position = 0;
            byte[] stored = new byte[Pdf.Length];
            await file.ReadExactlyAsync(stored);
            Assert.Equal(Pdf, stored);
            Assert.Equal(Pdf.Length, file.Length);
        }
    }

    [Theory]
    [InlineData("cv.exe", ContentType, 415, "UNSUPPORTED_EXTENSION")]
    [InlineData("cv.pdf", "application/pdf", 400, "INVALID_MULTIPART")]
    [InlineData("cv.pdf", null, 400, "INVALID_MULTIPART")]
    public async Task RefusedRequest_StoresNothing(string name, string? contentType, int status, string code)
    {
        bool stored = false;

        await AssertRefusedAsync(status, code, UploadReceiver.ReceiveAsync(
            new MemoryStream(Body(name, Pdf)),
            contentType,
            (content, token) =>
            {
                stored = true;
                return StoreNowhereAsync(content, token);
            },
            TimeSpan.FromMinutes(1),
            _clock,
            default));

        Assert.False(stored);
    }

    [Fact]
    public async Task TooLargeFile_StopsWhileTheBodyArrives()
    {
        var body = new EndlessBody(Head("cv.pdf"));

        await AssertRefusedAsync(413, "FILE_TOO_LARGE", ReceiveAsync(body, StoreNowhereAsync));

        Assert.InRange(
            body.BytesRead,
            UploadReceiver.MaximumFileSizeBytes,
            UploadReceiver.MaximumFileSizeBytes + (4 * UploadReceiver.BufferSize));
    }

    [Fact]
    public async Task SlowBody_StopsAfterTheAllowedTime()
    {
        Task<ReceivedFile> receive = ReceiveAsync(new SilentBody(), StoreNowhereAsync);
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(receive.IsCompleted);

        _clock.Advance(TimeSpan.FromSeconds(1));

        await AssertRefusedAsync(408, "UPLOAD_TIMEOUT", receive);
    }

    [Fact]
    public async Task CanceledRequest_IsNotATimeout()
    {
        using var request = new CancellationTokenSource();
        Task<ReceivedFile> receive = ReceiveAsync(new SilentBody(), StoreNowhereAsync, request.Token);

        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
    }

    [Theory]
    [InlineData("%PDF-1.7\n%%EOF\n", SupportedFileFormat.Png, "FILE_TYPE_MISMATCH")]
    [InlineData("PK\u0003\u0004", SupportedFileFormat.Docx, "INVALID_DOCX")]
    [InlineData("PK\u0003\u0004", SupportedFileFormat.Pdf, "INVALID_FILE_SIGNATURE")]
    [InlineData("text", SupportedFileFormat.Pdf, "INVALID_FILE_SIGNATURE")]
    public async Task ContentThatDoesNotMatchItsName_IsRefused(string content, SupportedFileFormat expected, string code)
    {
        await using var file = new FileStream(Path.Combine(_directory, "file"), FileMode.CreateNew);
        await file.WriteAsync(Encoding.ASCII.GetBytes(content));

        await AssertRefusedAsync(400, code, new FileFormatValidator().ValidateUploadAsync(file, expected, default));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Task<ReceivedFile> ReceiveAsync(
        Stream body,
        Func<Stream, CancellationToken, Task<ReceivedContent>> storeContent,
        CancellationToken cancellationToken = default) =>
        UploadReceiver.ReceiveAsync(
            body, ContentType, storeContent, TimeSpan.FromMinutes(1), _clock, cancellationToken);

    private static Task<ReceivedContent> StoreNowhereAsync(Stream content, CancellationToken cancellationToken) =>
        UploadReceiver.CopyContentAsync(content, Stream.Null, cancellationToken);

    private static async Task AssertRefusedAsync(int status, string code, Task receive)
    {
        FileIngestionException exception = await Assert.ThrowsAsync<FileIngestionException>(() => receive);
        Assert.Equal((status, code), (exception.StatusCode, exception.Code));
    }

    private static byte[] Head(string name) => Encoding.ASCII.GetBytes(
        $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\nContent-Type: application/pdf\r\n\r\n");

    private static byte[] Body(string name, byte[] content) =>
        [.. Head(name), .. content, .. Encoding.ASCII.GetBytes($"\r\n--{Boundary}--\r\n")];

    // Never ends, so only a limit that applies during the transfer can stop it.
    private sealed class EndlessBody(byte[] head) : TestBody
    {
        public long BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = buffer.Length;
            if (BytesRead == 0)
            {
                count = head.Length;
                head.CopyTo(buffer);
            }
            else
            {
                buffer.Span.Fill((byte)'a');
            }

            BytesRead += count;
            return ValueTask.FromResult(count);
        }
    }

    private sealed class SilentBody : TestBody
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private abstract class TestBody : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
