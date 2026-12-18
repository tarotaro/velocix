using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Minimal TCP source: accepts connections and streams bytes to each client until the
/// client closes the connection or the source is disposed. It is the download-direction
/// counterpart to <see cref="TcpSink"/> — used both as a self-contained server mode
/// (CLI <c>source</c>) and by loopback tests, so the receive data path and per-connection
/// accounting can be exercised without a third-party iperf3 reverse-mode server.
/// </summary>
public sealed class TcpSource : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _chunkSize;
    private Task? _acceptLoop;
    private long _bytesSent;

    public TcpSource(IPAddress address, int port, int chunkSize = 64 * 1024)
    {
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunk size must be positive.");
        _listener = new TcpListener(address, port);
        _chunkSize = chunkSize;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public long BytesSent => Interlocked.Read(ref _bytesSent);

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
                _ = Task.Run(() => StreamAsync(socket, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task StreamAsync(Socket socket, CancellationToken ct)
    {
        var payload = new byte[_chunkSize];
        Random.Shared.NextBytes(payload);
        try
        {
            using (socket)
            {
                while (!ct.IsCancellationRequested)
                {
                    int sent = await socket.SendAsync(payload, SocketFlags.None, ct).ConfigureAwait(false);
                    if (sent <= 0) break; // peer closed the receive side
                    Interlocked.Add(ref _bytesSent, sent);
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
