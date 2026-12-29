namespace FileSentry.UnitTests;

// Like a file on a disk that cannot read one of its sectors.
internal sealed class FailingFileStream(string path, int failingRead)
    : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0)
{
    // EIO
    public const int Error = 5;

    public int Reads { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        CountRead();
        return base.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        CountRead();
        return base.Read(buffer);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        CountRead();
        return base.ReadAsync(buffer, cancellationToken);
    }

    private void CountRead()
    {
        if (++Reads == failingRead)
        {
            throw new IOException("Simulated error of the disk.", Error);
        }
    }
}
