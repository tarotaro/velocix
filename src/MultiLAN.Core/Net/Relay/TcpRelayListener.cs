using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Engine;

namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// User-mode listen-side TCP relay (Phase 2, VELO-13). Accepts local connections on a
/// loopback-by-default endpoint and, for each one, opens an upstream connection through
/// the injected <see cref="ConnectionEngine"/> (so NIC pinning / selection and the engine's
/// connect retry / cancellation / timeout contract are reused unchanged, ADR 0003) and
/// relays bytes in both directions until either side closes.
///
/// This is the inverse boundary to the forward-proxy relay (VELO-11): that one dials out
/// through a proxy; this one terminates an inbound TCP connection locally and re-originates
/// it upstream. It is the safe user-mode precursor to Phase 5 transparent (WFP) control.
///
/// Scope (docs/adr/0006): TCP only, no authentication, no TLS termination, no WFP driver,
/// no transparent redirection, no admin privileges, no Windows routing/adapter changes.
/// The relay never logs or surfaces connection payload content. The injected engine is NOT
/// owned by the relay: the caller constructs and disposes it.
/// </summary>
public sealed class TcpRelayListener : IAsyncDisposable
{
    /// <summary>How long <see cref="DisposeAsync"/> waits for cancelled relay tasks to unwind.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Back-off after a transient accept error, so a persistent one cannot hot-spin the CPU.</summary>
    private static readonly TimeSpan TransientAcceptBackoff = TimeSpan.FromMilliseconds(50);

    private readonly TcpRelayOptions _options;
    private readonly ConnectionEngine _engine;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _cts = new();

    // In-flight relay tasks, tracked so DisposeAsync can drain them before disposing the
    // shared primitives (_cts / _slots). Without this, a slow-unwinding relay task's finally
    // (_slots.Release()) would race a disposed SemaphoreSlim (P2-1).
    private readonly ConcurrentDictionary<Task, byte> _relayTasks = new();

    private Socket? _listener;
    private IPEndPoint? _boundEndPoint;
    private Task? _acceptLoop;
    private int _started;
    private int _disposed;

    private long _accepted;
    private long _upstreamFailures;
    private long _bytesClientToUpstream;
    private long _bytesUpstreamToClient;
    private int _active;

    /// <param name="options">Validated relay configuration.</param>
    /// <param name="engine">
    /// The connection engine used to open the upstream side of each relayed connection.
    /// Its NIC bindings, strategy and operation timeout are honoured as-is. The relay does
    /// not dispose the engine.
    /// </param>
    public TcpRelayListener(TcpRelayOptions options, ConnectionEngine engine)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _slots = new SemaphoreSlim(options.MaxConcurrentConnections, options.MaxConcurrentConnections);
    }

    /// <summary>
    /// The endpoint the relay is actually bound to. Before <see cref="Start"/> this is the
    /// configured endpoint; afterwards it reflects the OS-assigned port (so a caller that
    /// configured port 0 can read the ephemeral port back). The bound endpoint is captured at
    /// <see cref="Start"/> time, so it remains readable after <see cref="DisposeAsync"/>.
    /// </summary>
    public IPEndPoint ListenEndPoint => _boundEndPoint ?? _options.ListenEndPoint;

    /// <summary>
    /// Binds the listen socket and starts accepting. Returns once bound, so the caller can
    /// read <see cref="ListenEndPoint"/>. Idempotency is not supported: calling twice throws.
    /// A failed bind leaves the listener un-started, so the caller may retry.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The relay listener has already been started.");

        var listener = new Socket(_options.ListenEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(_options.ListenEndPoint);
            listener.Listen(_options.Backlog);
        }
        catch
        {
            listener.Dispose();
            Interlocked.Exchange(ref _started, 0); // a failed bind is retryable
            throw;
        }

        _listener = listener;
        _boundEndPoint = (IPEndPoint)listener.LocalEndPoint!;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Captures a point-in-time snapshot of the relay counters.</summary>
    public TcpRelayStatistics Snapshot() => new()
    {
        AcceptedConnections = Interlocked.Read(ref _accepted),
        UpstreamConnectFailures = Interlocked.Read(ref _upstreamFailures),
        ActiveConnections = Volatile.Read(ref _active),
        BytesClientToUpstream = Interlocked.Read(ref _bytesClientToUpstream),
        BytesUpstreamToClient = Interlocked.Read(ref _bytesUpstreamToClient),
    };

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        Socket listener = _listener!;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Back-pressure: only accept once a relay slot is free, which bounds both
                // concurrently relayed connections and accepted-but-unhandled sockets.
                await _slots.WaitAsync(ct).ConfigureAwait(false);

                Socket client;
                try
                {
                    client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    _slots.Release();
                    break;
                }
                catch (Exception)
                {
                    // A transient accept error must not leak the reserved slot or kill the
                    // loop; a short back-off keeps a persistent error (e.g. EMFILE) from
                    // hot-spinning the CPU.
                    _slots.Release();
                    try { await Task.Delay(TransientAcceptBackoff, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                Interlocked.Increment(ref _accepted);
                Interlocked.Increment(ref _active);
                StartRelayTask(client, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void StartRelayTask(Socket client, CancellationToken ct)
    {
        Task task = RunRelayAsync(client, ct);
        _relayTasks[task] = 0;
        // Self-remove on completion. If the task is already done, the continuation runs now;
        // it was still added above first, so add-then-remove ordering holds.
        _ = task.ContinueWith(
            static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
            _relayTasks, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunRelayAsync(Socket client, CancellationToken ct)
    {
        try
        {
            await RelayAsync(client, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            // Defensive: DisposeAsync drains relay tasks before disposing _slots, so this
            // normally succeeds; the guard covers a drain that timed out on a stuck unwind.
            try { _slots.Release(); }
            catch (ObjectDisposedException) { /* disposed after a drain timeout */ }
        }
    }

    private async Task RelayAsync(Socket client, CancellationToken shutdownToken)
    {
        EngineConnection? upstream = null;
        try
        {
            try
            {
                upstream = await _engine.OpenAsync(_options.UpstreamEndPoint, shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                // Relay shutting down before the upstream connected: discard the inbound socket.
                return;
            }
            catch (Exception)
            {
                // Upstream open failed (all NIC attempts exhausted): the inbound socket MUST
                // be closed so a failed upstream never leaves a half-open accepted connection.
                Interlocked.Increment(ref _upstreamFailures);
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);

            Task clientToUpstream = PumpClientToUpstreamAsync(client, upstream, linked);
            Task upstreamToClient = PumpUpstreamToClientAsync(upstream, client, linked);
            await Task.WhenAll(clientToUpstream, upstreamToClient).ConfigureAwait(false);
        }
        finally
        {
            upstream?.Close();
            SafeClose(client);
        }
    }

    /// <summary>
    /// Copies inbound (client) bytes to the upstream connection. On a clean inbound EOF it
    /// half-closes the upstream send side (propagating the FIN) and returns without tearing
    /// down the other direction, so the upstream reply still drains. Any error cancels the
    /// shared token to abort both directions.
    /// </summary>
    private async Task PumpClientToUpstreamAsync(Socket client, EngineConnection upstream, CancellationTokenSource linked)
    {
        var buffer = new byte[_options.BufferSize];
        try
        {
            while (true)
            {
                int n = await ReceiveFromSocketAsync(client, buffer, linked.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    upstream.ShutdownSend();
                    return;
                }

                await SendToUpstreamAsync(upstream, buffer.AsMemory(0, n), linked.Token).ConfigureAwait(false);
                Interlocked.Add(ref _bytesClientToUpstream, n);
            }
        }
        catch (Exception)
        {
            Cancel(linked);
        }
    }

    /// <summary>
    /// Copies upstream bytes back to the inbound (client) socket. On a clean upstream EOF it
    /// half-closes the client send side and returns. Any error cancels the shared token.
    /// </summary>
    private async Task PumpUpstreamToClientAsync(EngineConnection upstream, Socket client, CancellationTokenSource linked)
    {
        var buffer = new byte[_options.BufferSize];
        try
        {
            while (true)
            {
                int n = await ReceiveFromUpstreamAsync(upstream, buffer, linked.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    TryShutdownSend(client);
                    return;
                }

                await SendToSocketAsync(client, buffer.AsMemory(0, n), linked.Token).ConfigureAwait(false);
                Interlocked.Add(ref _bytesUpstreamToClient, n);
            }
        }
        catch (Exception)
        {
            Cancel(linked);
        }
    }

    private async Task<int> ReceiveFromSocketAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        if (_options.IdleTimeout is not { } idle)
            return await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opCts.CancelAfter(idle);
        return await socket.ReceiveAsync(buffer, SocketFlags.None, opCts.Token).ConfigureAwait(false);
    }

    private async Task<int> ReceiveFromUpstreamAsync(EngineConnection upstream, Memory<byte> buffer, CancellationToken ct)
    {
        if (_options.IdleTimeout is not { } idle)
            return await upstream.ReceiveAsync(buffer, ct).ConfigureAwait(false);

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opCts.CancelAfter(idle);
        return await upstream.ReceiveAsync(buffer, opCts.Token).ConfigureAwait(false);
    }

    private async Task SendToSocketAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent;
            if (_options.IdleTimeout is { } idle)
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                opCts.CancelAfter(idle);
                sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, opCts.Token).ConfigureAwait(false);
            }
            else
            {
                sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, ct).ConfigureAwait(false);
            }

            if (sent <= 0) throw new IOException("client accepted no bytes.");
            offset += sent;
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> to the upstream connection. The idle timeout is applied
    /// per send op here too, symmetric with the other three pump directions (ADR 0006 §4): a
    /// blocked upstream send must not keep a stalled relay alive forever even when only
    /// <see cref="TcpRelayOptions.IdleTimeout"/> is set (independent of the engine's own
    /// <c>OperationTimeout</c>).
    /// </summary>
    private async Task SendToUpstreamAsync(EngineConnection upstream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent;
            if (_options.IdleTimeout is { } idle)
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                opCts.CancelAfter(idle);
                sent = await upstream.SendAsync(data.Slice(offset), opCts.Token).ConfigureAwait(false);
            }
            else
            {
                sent = await upstream.SendAsync(data.Slice(offset), ct).ConfigureAwait(false);
            }

            if (sent <= 0) throw new IOException("upstream accepted no bytes.");
            offset += sent;
        }
    }

    private static void Cancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* relay already torn down */ }
    }

    private static void TryShutdownSend(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (Exception) { /* already closed/broken */ }
    }

    private static void SafeClose(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (Exception) { /* already closed/broken */ }
        socket.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* already disposed */ }

        _listener?.Dispose();

        if (_acceptLoop is { } loop)
        {
            try { await loop.ConfigureAwait(false); }
            catch (Exception) { /* accept loop ended by cancellation */ }
        }

        // Drain in-flight relay tasks (all cancelled above) before disposing the shared
        // primitives, so a slow unwind's _slots.Release() cannot hit a disposed SemaphoreSlim.
        // The accept loop has stopped, so no new relay task can be registered past this point.
        Task[] inFlight = _relayTasks.Keys.ToArray();
        if (inFlight.Length > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(DrainTimeout).ConfigureAwait(false); }
            catch (Exception) { /* drain timed out or a relay faulted on cancellation */ }
        }

        _cts.Dispose();
        _slots.Dispose();
    }
}
