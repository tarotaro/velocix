using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Minimal TCP sink: accepts connections and drains all received bytes. Used both as a
/// self-contained server mode (CLI <c>sink</c>) and by loopback tests, so the data path
/// and per-connection accounting can be exercised without a third-party iperf3 server.
///
/// Shutdown (VELO-163): every accepted socket is owned by its connection task, which
/// releases it in a finally block even when cancellation arrives before the task starts.
/// DisposeAsync stops accepting, waits for the accept loop, then waits for every
/// connection task, so when it returns all sockets are released (peers observe the
/// disconnect) and <see cref="BytesReceived"/> is final. Finished connection tasks remove
/// themselves from the tracking list, so a long run neither accumulates completed tasks
/// nor leaks sockets across benchmark iterations.
/// </summary>
public sealed class TcpSink : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _connections = new();
    private readonly object _connectionsGate = new();
    private Task? _acceptLoop;
    private long _bytesReceived;

    public TcpSink(IPAddress address, int port) => _listener = new TcpListener(address, port);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    public void Start() => Start(null);

    // The shutdown regression stops the endpoint at the accept-to-handler handoff.
    internal void Start(Action? onAccepted)
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token, onAccepted));
    }

    private async Task AcceptLoopAsync(CancellationToken ct, Action? onAccepted)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                try { onAccepted?.Invoke(); }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                // The connection task owns the socket and releases it even when
                // cancellation lands before it starts: passing ct to Task.Run would
                // cancel the task before DrainAsync runs and leak the socket. Tracking
                // the task lets DisposeAsync wait for every connection (VELO-163).
                TrackConnection(Task.Run(() => HandleConnectionAsync(socket, ct)));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        // Shutdown race (VELO-163 review): DisposeAsync can stop the listener between
        // this loop's cancellation check and the next AcceptSocketAsync call, which
        // throws InvalidOperationException instead of honouring the token. Swallow it
        // only while shutdown is in progress, so the loop still exits and DisposeAsync
        // waits for every connection task (and disposes the CTS).
        catch (InvalidOperationException) when (ct.IsCancellationRequested) { }
    }

    private async Task HandleConnectionAsync(Socket socket, CancellationToken ct)
    {
        try
        {
            await DrainAsync(socket, ct).ConfigureAwait(false);
        }
        finally
        {
            // Release the connection deterministically: shut down first so the peer
            // observes a clean EOF (closing with pending data resets instead), then
            // dispose the handle. Ownership lives here, not in DrainAsync (VELO-163).
            try { socket.Shutdown(SocketShutdown.Both); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            socket.Dispose();
        }
    }

    private async Task DrainAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                if (read == 0) break;
                Interlocked.Add(ref _bytesReceived, read);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void TrackConnection(Task connection)
    {
        lock (_connectionsGate)
        {
            _connections.Add(connection);
            // Remove the task as soon as its connection finishes so a long run never
            // accumulates completed tasks in the tracking list (VELO-163). Reading
            // Exception keeps a faulted task from surfacing as unobserved.
            _ = connection.ContinueWith(
                finished =>
                {
                    _ = finished.Exception;
                    lock (_connectionsGate)
                    {
                        _connections.Remove(finished);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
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
        // The accept loop tracks every socket it accepted before it exits, so this
        // snapshot holds all of them. Awaiting each task guarantees that sockets are
        // released, peers observe the disconnect, and _bytesReceived is final when
        // DisposeAsync returns (VELO-163).
        Task[] pending;
        lock (_connectionsGate)
        {
            pending = _connections.ToArray();
            _connections.Clear();
        }
        foreach (Task connection in pending)
        {
            try { await connection.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }
        _cts.Dispose();
    }
}
