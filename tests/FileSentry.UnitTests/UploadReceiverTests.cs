using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Application.Files;

namespace FileSentry.UnitTests;

// The part of an upload that does not depend on the mode. The integration tests cover the rest together with Full.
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
        await using FileStream file = OpenFileWithoutAName();

        ReceivedFile received = await ReceiveAsync(
            new MemoryStream(Body(FilePart("cv.pdf", Pdf))),
            (content, token) => UploadReceiver.CopyContentAsync(content, file, token));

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
            await new FileFormatValidator().ValidateUploadAsync(file, received.ExpectedFormat, default));
        file.Position = 0;
        byte[] stored = new byte[Pdf.Length];
        await file.ReadExactlyAsync(stored);
        Assert.Equal(Pdf, stored);
        Assert.Equal(Pdf.Length, file.Length);
    }

    [Fact]
    public async Task ErrorAfterTheFile_ClosesThePrivateFile()
    {
        FileStream? opened = null;
        long storedBytes = 0;

        await AssertRefusedAsync(400, "MULTIPLE_FILES", ReceiveAndCloseAsync());

        Assert.Equal(Pdf.Length, storedBytes);
        Assert.True(opened!.SafeFileHandle.IsClosed);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));

        async Task ReceiveAndCloseAsync()
        {
            await using FileStream file = OpenFileWithoutAName();
            opened = file;
            await ReceiveAsync(
                new MemoryStream(Body(FilePart("cv.pdf", Pdf), FilePart("second.pdf", Pdf))),
                async (content, token) =>
                {
                    ReceivedContent received = await UploadReceiver.CopyContentAsync(content, file, token);
                    storedBytes = received.SizeBytes;
                    return received;
                });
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
            new MemoryStream(Body(FilePart(name, Pdf))),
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

    // The value at each limit is accepted, so nothing but the limit refuses the next one.
    [Theory]
    [InlineData(128, 8, 16 * 1024, true)]
    [InlineData(129, 8, 16 * 1024, false)]
    [InlineData(128, 9, 16 * 1024, false)]
    [InlineData(128, 8, (16 * 1024) + 1, false)]
    public async Task Form_HasLimits(int boundaryLength, int parts, int fieldBytes, bool accepted)
    {
        string boundary = new('b', boundaryLength);
        byte[] field = Part("form-data; name=\"field\"", new byte[fieldBytes], boundary);
        byte[][] all = [FilePart("cv.pdf", Pdf, boundary), .. Enumerable.Repeat(field, parts - 1)];
        Task<ReceivedFile> receive = UploadReceiver.ReceiveAsync(
            new MemoryStream([.. all.SelectMany(part => part), .. End(boundary)]),
            $"multipart/form-data; boundary={boundary}",
            StoreNowhereAsync,
            TimeSpan.FromMinutes(1),
            _clock,
            default);

        if (accepted)
        {
            Assert.Equal(Pdf.Length, (await receive).Content.SizeBytes);
        }
        else
        {
            await AssertRefusedAsync(400, "INVALID_MULTIPART", receive);
        }
    }

    [Fact]
    public async Task TooLargeFile_StopsWhileTheBodyArrives()
    {
        var body = new EndlessBody(FilePart("cv.pdf", []));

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

        await AssertRefusedAsync(408, "UPLOAD_TIMEOUT", receive.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task CanceledRequest_IsNotATimeout()
    {
        using var request = new CancellationTokenSource();
        Task<ReceivedFile> receive = ReceiveAsync(new SilentBody(), StoreNowhereAsync, request.Token);

        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    // Only the time limit alone gives a 408. The read ends after both have happened, or without any of them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledRead_IsATimeoutOnlyBecauseOfTheTimeLimit(bool requestAndTimeEnded)
    {
        using var request = new CancellationTokenSource();
        var body = new HeldBody();
        Task<ReceivedFile> receive = ReceiveAsync(body, StoreNowhereAsync, request.Token);
        if (requestAndTimeEnded)
        {
            await request.CancelAsync();
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        body.CancelRead();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive.WaitAsync(TimeSpan.FromSeconds(30)));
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

    private FileStream OpenFileWithoutAName()
    {
        string path = Path.Combine(_directory, "upload");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
        File.Delete(path);
        return file;
    }

    private static byte[] FilePart(string name, byte[] content, string boundary = Boundary) => Part(
        $"form-data; name=\"file\"; filename=\"{name}\"\r\nContent-Type: application/pdf", content, boundary);

    private static byte[] Part(string disposition, byte[] content, string boundary) =>
        [.. Encoding.ASCII.GetBytes($"\r\n--{boundary}\r\nContent-Disposition: {disposition}\r\n\r\n"), .. content];

    private static byte[] End(string boundary) => Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");

    private static byte[] Body(params byte[][] parts) => [.. parts.SelectMany(part => part), .. End(Boundary)];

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

    // Ignores its token, so the test decides when the read ends.
    private sealed class HeldBody : TestBody
    {
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CancelRead() => _read.SetCanceled();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) => new(_read.Task);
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
