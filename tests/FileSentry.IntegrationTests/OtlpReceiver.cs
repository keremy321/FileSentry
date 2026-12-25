using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FileSentry.IntegrationTests;

// A small HTTP/1.1 server that keeps what it receives. Raw sockets, so that a test can also answer
// like a broken or hostile collector.
internal sealed class OtlpReceiver : IAsyncDisposable
{
    public static readonly byte[] Success = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<(string Head, byte[] Body)> _requests = new();
    private readonly Func<NetworkStream, CancellationToken, Task> _answer;
    private readonly Task _acceptTask;
    private int _connections;

    public OtlpReceiver(Func<NetworkStream, CancellationToken, Task>? answer = null)
    {
        _answer = answer ?? ((stream, cancellationToken) =>
            stream.WriteAsync(Success, cancellationToken).AsTask());
        _listener.Start();
        _acceptTask = AcceptAsync();
    }

    public string Endpoint => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public int Connections => Volatile.Read(ref _connections);

    public IReadOnlyList<(string Head, byte[] Body)> Requests => [.. _requests];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        // First, because a listener that has stopped does not accept that it is asked for another connection.
        await _acceptTask;
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                connections.Add(ServeAsync(client));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using NetworkStream stream = client.GetStream();
                while (await ReadHeadAsync(stream) is { } head)
                {
                    string length = head.Split("\r\n")
                        .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    byte[] body = new byte[int.Parse(length.Split(':')[1])];
                    await stream.ReadExactlyAsync(body, _stop.Token);
                    _requests.Enqueue((head, body));
                    await _answer(stream, _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException)
            {
            }
        }
    }

    private async Task<string?> ReadHeadAsync(NetworkStream stream)
    {
        var head = new StringBuilder();
        byte[] buffer = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(buffer, _stop.Token) == 0)
            {
                return null;
            }

            head.Append((char)buffer[0]);
        }

        return head.ToString();
    }
}
