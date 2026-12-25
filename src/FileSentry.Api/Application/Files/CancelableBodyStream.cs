using System.Buffers;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;

namespace FileSentry.Api.Application.Files;

// Reads a request body so that a cancelled read leaves the connection usable. Cancelling a read
// of Request.Body through its token leaves Kestrel's body reader in the middle of a read: it
// then cannot discard the rest of the body, logs an error, and drops the connection, often
// before the client has received the response. Ending the pending read avoids that.
public sealed class CancelableBodyStream(PipeReader body) : Stream
{
    // True if the client went away before the body was complete. Only the metrics use it.
    public bool ConnectionLost { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadResult result;
        try
        {
            await using (cancellationToken.UnsafeRegister(
                static reader => ((PipeReader)reader!).CancelPendingRead(),
                body))
            {
                result = await body.ReadAsync(CancellationToken.None);
            }
        }
        catch (Exception exception) when (IsConnectionLoss(exception))
        {
            ConnectionLost = true;
            throw;
        }

        ReadOnlySequence<byte> available = result.Buffer;
        if (result.IsCanceled)
        {
            body.AdvanceTo(available.Start);
            throw new OperationCanceledException(cancellationToken);
        }

        int count = (int)Math.Min(buffer.Length, available.Length);
        ReadOnlySequence<byte> read = available.Slice(0, count);
        read.CopyTo(buffer.Span);
        // The sequence must not be used after this.
        body.AdvanceTo(read.End);
        return count;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    // Kestrel cancels the request only a moment after this exception. It has no type or status of its own
    // for a body that ends too early, so only the message tells it from an invalid body.
    private static bool IsConnectionLoss(Exception exception) =>
        exception is ConnectionResetException or ConnectionAbortedException
            or BadHttpRequestException { Message: "Unexpected end of request content." };
}
