using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Minimal TCP sink: accepts connections and drains all received bytes. Used both as a
/// self-contained server mode (CLI <c>sink</c>) and by loopback tests, so the data path
/// and per-connection accounting can be exercised without a third-party iperf3 server.
/// </summary>
public sealed class TcpSink : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;
    private long _bytesReceived;

    public TcpSink(IPAddress address, int port) => _listener = new TcpListener(address, port);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => DrainAsync(socket, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task DrainAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            using (socket)
            {
                while (!ct.IsCancellationRequested)
                {
                    int read = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                    if (read == 0) break;
                    Interlocked.Add(ref _bytesReceived, read);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _cts.Dispose();
    }
}
