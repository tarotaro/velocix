using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net.Relay;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Local, user-mode forward-proxy server (VELO-29). Accepts inbound HTTP CONNECT / SOCKS5
/// connections on a loopback-by-default endpoint with no authentication, parses the
/// client-requested destination, and — for each new connection — opens that destination
/// through the injected <see cref="ConnectionEngine"/> so new connections are distributed
/// across physical NICs (connection-level, per ADR 0002/0003) while an established tunnel
/// stays on its NIC. The relayed byte stream (including TLS) is opaque: VELOCIX never
/// decrypts it.
///
/// This is the server counterpart to the client-side negotiators (<c>HttpConnectProxyNegotiator</c>
/// / <c>Socks5ProxyNegotiator</c>) and reuses the same bidirectional pump as the listen-side
/// relay (<see cref="DuplexRelayPump"/>). A <see cref="ProxyDestinationPolicy"/> provides the
/// loop/LAN/VPN exclusion boundary: by default only public internet destinations are dialed,
/// so loopback/LAN/Tailscale/VPN traffic is never re-originated and the proxy cannot be looped
/// onto its own listener. A refused or failed request gets the protocol's refusal reply and
/// the client falls back to its normal path.
///
/// Scope (docs/adr/0005, 0006, 0010): TCP only; no TLS termination, no WFP driver, no
/// transparent redirection, no admin privileges, no Windows routing/adapter/DNS changes. DNS
/// resolution uses the normal system resolver. The injected engine is NOT owned by the server.
/// </summary>
public sealed class ForwardProxyServer : IAsyncDisposable
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TransientAcceptBackoff = TimeSpan.FromMilliseconds(50);

    private readonly ForwardProxyOptions _options;
    private readonly ConnectionEngine _engine;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolver;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _connectionTasks = new();

    private Socket? _listener;
    private IPEndPoint? _boundEndPoint;
    private Task? _acceptLoop;
    private int _started;
    private int _disposed;

    private long _accepted;
    private long _rejectedHandshakes;
    private long _policyRefusals;
    private long _upstreamFailures;
    private long _tunnelsEstablished;
    private long _bytesClientToUpstream;
    private long _bytesUpstreamToClient;
    private int _active;

    /// <param name="options">Validated server configuration.</param>
    /// <param name="engine">
    /// The connection engine used to open the upstream side of each tunnel. Its NIC bindings,
    /// strategy and operation timeout are honoured as-is; the server does not dispose it.
    /// </param>
    /// <param name="resolver">
    /// Optional DNS resolver seam (host, token) =&gt; addresses. Defaults to the system
    /// resolver (<see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>). VELOCIX
    /// never hijacks DNS; this seam exists for testability only.
    /// </param>
    public ForwardProxyServer(
        ForwardProxyOptions options,
        ConnectionEngine engine,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _resolver = resolver ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _slots = new SemaphoreSlim(options.MaxConcurrentConnections, options.MaxConcurrentConnections);
    }

    /// <summary>
    /// The endpoint the server is actually bound to. Before <see cref="Start"/> this is the
    /// configured endpoint; afterwards it reflects the OS-assigned port (so a caller that
    /// configured port 0 can read the ephemeral port back).
    /// </summary>
    public IPEndPoint ListenEndPoint => _boundEndPoint ?? _options.ListenEndPoint;

    /// <summary>Binds the listen socket and starts accepting. Calling twice throws.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The forward proxy server has already been started.");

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

    /// <summary>Captures a point-in-time snapshot of the server counters.</summary>
    public ForwardProxyStatistics Snapshot() => new()
    {
        AcceptedConnections = Interlocked.Read(ref _accepted),
        RejectedHandshakes = Interlocked.Read(ref _rejectedHandshakes),
        PolicyRefusals = Interlocked.Read(ref _policyRefusals),
        UpstreamConnectFailures = Interlocked.Read(ref _upstreamFailures),
        TunnelsEstablished = Interlocked.Read(ref _tunnelsEstablished),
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
                    _slots.Release();
                    try { await Task.Delay(TransientAcceptBackoff, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                Interlocked.Increment(ref _accepted);
                Interlocked.Increment(ref _active);
                StartConnectionTask(client, ct);
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
    }

    private void StartConnectionTask(Socket client, CancellationToken ct)
    {
        Task task = RunConnectionAsync(client, ct);
        _connectionTasks[task] = 0;
        _ = task.ContinueWith(
            static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
            _connectionTasks, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunConnectionAsync(Socket client, CancellationToken ct)
    {
        try
        {
            await HandleConnectionAsync(client, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            try { _slots.Release(); }
            catch (ObjectDisposedException) { /* disposed after a drain timeout */ }
        }
    }

    private async Task HandleConnectionAsync(Socket client, CancellationToken shutdownToken)
    {
        EngineConnection? upstream = null;
        try
        {
            // --- Handshake (bounded by the handshake timeout). ---
            InboundProxyConnection inbound;
            try
            {
                using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
                hsCts.CancelAfter(_options.HandshakeTimeout);
                inbound = await InboundProxyConnection.AcceptAsync(client, _options.MaxHandshakeBytes, hsCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return; // shutting down
            }
            catch (Exception)
            {
                // Malformed / unsupported / timed-out handshake: no meaningful reply, just close.
                Interlocked.Increment(ref _rejectedHandshakes);
                return;
            }

            // --- Resolve destination and apply the exclusion policy. ---
            IReadOnlyList<IPAddress> allowed;
            try
            {
                allowed = await ResolveAllowedAsync(inbound.Target, shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // DNS failure: tell the client the host is unreachable, then close.
                Interlocked.Increment(ref _upstreamFailures);
                await TryWriteFailureAsync(inbound, ProxyFailure.UpstreamUnreachable, shutdownToken).ConfigureAwait(false);
                return;
            }

            if (allowed.Count == 0)
            {
                Interlocked.Increment(ref _policyRefusals);
                await TryWriteFailureAsync(inbound, ProxyFailure.PolicyRefused, shutdownToken).ConfigureAwait(false);
                return;
            }

            // --- Open the upstream through the NIC-distributing engine (try each allowed address). ---
            upstream = await OpenUpstreamAsync(allowed, inbound.Target.Port, shutdownToken).ConfigureAwait(false);
            if (upstream is null)
            {
                Interlocked.Increment(ref _upstreamFailures);
                await TryWriteFailureAsync(inbound, ProxyFailure.UpstreamUnreachable, shutdownToken).ConfigureAwait(false);
                return;
            }

            // --- Tunnel established: acknowledge, then relay opaquely. ---
            try
            {
                await inbound.WriteSucceededAsync(shutdownToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return; // client vanished before the ack landed
            }

            Interlocked.Increment(ref _tunnelsEstablished);

            await DuplexRelayPump.RunAsync(
                client, upstream, _options.BufferSize, _options.IdleTimeout,
                n => Interlocked.Add(ref _bytesClientToUpstream, n),
                n => Interlocked.Add(ref _bytesUpstreamToClient, n),
                shutdownToken).ConfigureAwait(false);
        }
        finally
        {
            upstream?.Close();
            SafeClose(client);
        }
    }

    /// <summary>
    /// Resolves the target (DNS for a domain name; the literal itself otherwise) and returns
    /// the subset of addresses the destination policy permits, preserving order. The server's
    /// own bound listen endpoint is additionally excluded as a defensive anti-loop guard.
    /// </summary>
    private async Task<IReadOnlyList<IPAddress>> ResolveAllowedAsync(ProxyRequestTarget target, CancellationToken ct)
    {
        IPAddress[] candidates = target.Literal is { } literal
            ? new[] { literal }
            : await _resolver(target.Host, ct).ConfigureAwait(false);

        IPEndPoint bound = ListenEndPoint;
        var allowed = new List<IPAddress>(candidates.Length);
        foreach (IPAddress address in candidates)
        {
            // Defensive anti-loop: never dial our own listener, even if a policy opt-in would
            // otherwise permit the address (e.g. AllowLoopback for tests).
            if (target.Port == bound.Port && address.Equals(bound.Address))
                continue;

            if (_options.Policy.Evaluate(address).Allowed)
                allowed.Add(address);
        }

        return allowed;
    }

    private async Task<EngineConnection?> OpenUpstreamAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken ct)
    {
        foreach (IPAddress address in addresses)
        {
            try
            {
                return await _engine.OpenAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // This address failed on every NIC attempt; try the next resolved address.
            }
        }

        return null;
    }

    private static async Task TryWriteFailureAsync(InboundProxyConnection inbound, ProxyFailure reason, CancellationToken ct)
    {
        try { await inbound.WriteFailedAsync(reason, ct).ConfigureAwait(false); }
        catch (Exception) { /* client already gone; nothing to deliver */ }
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

        Task[] inFlight = _connectionTasks.Keys.ToArray();
        if (inFlight.Length > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(DrainTimeout).ConfigureAwait(false); }
            catch (Exception) { /* drain timed out or a connection faulted on cancellation */ }
        }

        _cts.Dispose();
        _slots.Dispose();
    }
}
