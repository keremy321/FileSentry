using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FileSentry.IntegrationTests;

// Speaks the clamd protocol on a real TCP port, so that outages look the same to the real client. A
// stopped instance refuses connections. It keeps its port, so it can come back.
internal sealed class FakeClamd : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> _scans = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stopping;
    private Task _accepting = Task.CompletedTask;
    private int _pings;

    public FakeClamd()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
    }

    public int Port { get; }

    public int Pings => Volatile.Read(ref _pings);

    public IReadOnlyList<string> Scans => [.. _scans];

    // Accepts connections and reads commands, but never answers, like a clamd that loads signatures.
    public bool Silent { get; set; }

    public string Version { get; set; } = "ClamAV test-version/28221/Thu Dec 24 06:26:25 2026";

    // The answer to a scan. Null closes the connection without one, like a crash.
    public Func<string, string?> Answer { get; set; } = content =>
        content.Contains("infected", StringComparison.Ordinal) ? "stream: Test-Signature FOUND" : "stream: OK";

    public void Start()
    {
        _stopping = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _accepting = AcceptAsync(_listener, _stopping.Token);
    }

    public async Task StopAsync()
    {
        if (_stopping is null)
        {
            return;
        }

        await _stopping.CancelAsync();
        _listener!.Stop();
        await _accepting;
        _stopping.Dispose();
        _stopping = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                connections.Add(ServeAsync(
                    await listener.AcceptTcpClientAsync(cancellationToken),
                    cancellationToken));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                string command = await ReadCommandAsync(stream, cancellationToken);
                if (command == "zPING")
                {
                    Interlocked.Increment(ref _pings);
                }

                if (Silent)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                string? answer = command switch
                {
                    "zPING" => "PONG",
                    "zVERSION" => Version,
                    "zINSTREAM" => await ScanAsync(stream, cancellationToken),
                    _ => "UNKNOWN COMMAND"
                };
                if (answer is not null)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(answer + "\0"), cancellationToken);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
        }
    }

    private async Task<string?> ScanAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();
        byte[] prefix = new byte[sizeof(uint)];
        while (true)
        {
            await stream.ReadExactlyAsync(prefix, cancellationToken);
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(prefix));
            if (length == 0)
            {
                break;
            }

            byte[] chunk = new byte[length];
            await stream.ReadExactlyAsync(chunk, cancellationToken);
            content.Write(chunk);
        }

        string text = Encoding.ASCII.GetString(content.ToArray());
        _scans.Enqueue(text);
        return Answer(text);
    }

    private static async Task<string> ReadCommandAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var command = new StringBuilder();
        byte[] next = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(next, cancellationToken);
            if (next[0] == 0)
            {
                return command.ToString();
            }

            command.Append((char)next[0]);
        }
    }
}
