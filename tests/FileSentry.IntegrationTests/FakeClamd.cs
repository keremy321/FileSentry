using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FileSentry.Api.Infrastructure.Scanning;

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
    private int _selfTests;
    private int _connections;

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

    // The answers to the self-test of the API, by the name of the check. Those contents are not in Scans, and Answer
    // does not see them. By default like a ClamAV with the settings of FileSentry.
    public Func<string, string?> SelfTestAnswer { get; set; } = PassSelfTest;

    // How often a self-test began.
    public int SelfTests => Volatile.Read(ref _selfTests);

    public int Connections => Volatile.Read(ref _connections);

    public static string PassSelfTest(string check) => check switch
    {
        "malware" or "pdf" => "stream: Eicar-Test-Signature FOUND",
        "limits" or "cache" => "stream: Heuristics.Limits.Exceeded.MaxRecursion FOUND",
        "harmless" => "stream: OK",
        "cab" or "container" => "stream: Heuristics.Limits.Exceeded.Cab.UNOFFICIAL FOUND",
        "chm" or "types" or "page" => "stream: Heuristics.Limits.Exceeded.Chm.UNOFFICIAL FOUND",
        "7z" => "stream: Heuristics.Limits.Exceeded.SevenZip.UNOFFICIAL FOUND",
        "egg" => "stream: Heuristics.Limits.Exceeded.Egg.UNOFFICIAL FOUND",
        "iso" => "stream: Heuristics.Limits.Exceeded.Iso.UNOFFICIAL FOUND",
        "image" => "stream: Heuristics.Limits.Exceeded.Image.UNOFFICIAL FOUND",
        _ => throw new ArgumentOutOfRangeException(nameof(check), check, "Unknown check.")
    };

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
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
                // On another thread, because an answer of a test can block.
                connections.Add(Task.Run(() => ServeAsync(client, cancellationToken), CancellationToken.None));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _connections);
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

        byte[] bytes = content.ToArray();
        if (ClamAvSelfTestCheck.All.FirstOrDefault(check => check.Content.AsSpan().SequenceEqual(bytes)) is { } selfTest)
        {
            if (selfTest == ClamAvSelfTestCheck.All[0])
            {
                Interlocked.Increment(ref _selfTests);
            }

            return SelfTestAnswer(selfTest.Name);
        }

        string text = Encoding.ASCII.GetString(bytes);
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
