using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Net.Datagram;

namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// User-mode UDP relay (Phase 6, VELO-52). Receives datagrams on a loopback-by-default
/// endpoint and, for each distinct client source endpoint (one 5-tuple flow), opens a
/// NIC-pinned upstream UDP flow through the injected <see cref="INicBoundDatagramBinder"/>
/// and distributes that choice across the available NICs with the injected
/// <see cref="IDatagramFlowNicSelector"/>. Datagrams are shuttled both ways: client → the
/// flow's pinned NIC → upstream, and upstream → back to the originating client. A flow is
/// pinned to one NIC for its whole life and is never split or migrated (ADR 0009 decisions
/// 1/3), mirroring the TCP "one connection = one NIC" rule.
///
/// This is the datagram counterpart of <see cref="TcpRelayListener"/>: a safe user-mode
/// precursor to any future transparent (WFP) UDP control. It never reads, logs or surfaces
/// datagram payload content, touches only its own sockets (no DNS/DHCP/ARP/ND capture, no
/// implicit whole-traffic interception), and makes no WFP, driver, admin or Windows network
/// configuration change (ADR 0009 decision 5, ADR 0014). Reliability, ordering, congestion
/// control, encryption and QUIC are explicitly out of scope — the relay only pins egress and
/// counts bytes. The injected binder and selector are NOT owned by the relay.
/// </summary>
public sealed class UdpRelayListener : IAsyncDisposable
{
    /// <summary>How long <see cref="DisposeAsync"/> waits for cancelled pump tasks to unwind.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Back-off after a transient receive error, so a persistent one cannot hot-spin the CPU.</summary>
    private static readonly TimeSpan TransientReceiveBackoff = TimeSpan.FromMilliseconds(50);

    private readonly UdpRelayOptions _options;
    private readonly IDatagramFlowNicSelector _selector;
    private readonly INicBoundDatagramBinder _binder;
    private readonly CancellationTokenSource _cts = new();

    // Active flows keyed by the client's source endpoint. IPEndPoint has value equality,
    // so the same client address:port maps back to its existing flow.
    private readonly ConcurrentDictionary<IPEndPoint, RelayFlow> _flows = new();

    // In-flight pump tasks, tracked so DisposeAsync can drain them before disposing _cts.
    private readonly ConcurrentDictionary<Task, byte> _pumpTasks = new();

    // Per-NIC accumulators, created lazily the first time a flow is pinned to a NIC.
    private readonly ConcurrentDictionary<string, NicAccumulator> _perNic = new();

    private Socket? _listener;
    private IPEndPoint? _boundEndPoint;
    private Task? _receiveLoop;
    private Task? _sweepLoop;
    private int _started;
    private int _disposed;

    private long _flowsOpened;
    private long _flowsRejected;
    private long _upstreamBindFailures;
    private int _activeFlows;
    private long _datagramsClientToUpstream;
    private long _datagramsUpstreamToClient;
    private long _bytesClientToUpstream;
    private long _bytesUpstreamToClient;

    /// <param name="options">Validated relay configuration.</param>
    /// <param name="selector">Flow-level NIC distributor (RR / weighted / least-connections).</param>
    /// <param name="binder">Opens the NIC-pinned upstream UDP flow for each client flow.</param>
    public UdpRelayListener(UdpRelayOptions options, IDatagramFlowNicSelector selector, INicBoundDatagramBinder binder)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _selector = selector ?? throw new ArgumentNullException(nameof(selector));
        _binder = binder ?? throw new ArgumentNullException(nameof(binder));
    }

    /// <summary>
    /// The endpoint the relay is actually bound to. Before <see cref="Start"/> this is the
    /// configured endpoint; afterwards it reflects the OS-assigned port (so a caller that
    /// configured port 0 can read the ephemeral port back). Captured at <see cref="Start"/>
    /// time, so it remains readable after <see cref="DisposeAsync"/>.
    /// </summary>
    public IPEndPoint ListenEndPoint => _boundEndPoint ?? _options.ListenEndPoint;

    /// <summary>
    /// Binds the listen socket and starts receiving. Returns once bound, so the caller can
    /// read <see cref="ListenEndPoint"/>. Idempotency is not supported: calling twice throws.
    /// A failed bind leaves the listener un-started, so the caller may retry.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The UDP relay listener has already been started.");

        var listener = new Socket(_options.ListenEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // Suppress the Windows behaviour where an ICMP port-unreachable from a prior send
            // surfaces as a ConnectionReset on the next receive and would otherwise tear the
            // loop's receive down. Best-effort: the control code is Windows-only.
            TryDisableUdpConnReset(listener);
            listener.Bind(_options.ListenEndPoint);
        }
        catch
        {
            listener.Dispose();
            Interlocked.Exchange(ref _started, 0); // a failed bind is retryable
            throw;
        }

        _listener = listener;
        _boundEndPoint = (IPEndPoint)listener.LocalEndPoint!;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _sweepLoop = Task.Run(() => SweepLoopAsync(_cts.Token));
    }

    /// <summary>Captures a point-in-time snapshot of the relay counters.</summary>
    public UdpRelayStatistics Snapshot() => new()
    {
        FlowsOpened = Interlocked.Read(ref _flowsOpened),
        FlowsRejected = Interlocked.Read(ref _flowsRejected),
        UpstreamBindFailures = Interlocked.Read(ref _upstreamBindFailures),
        ActiveFlows = Volatile.Read(ref _activeFlows),
        DatagramsClientToUpstream = Interlocked.Read(ref _datagramsClientToUpstream),
        DatagramsUpstreamToClient = Interlocked.Read(ref _datagramsUpstreamToClient),
        BytesClientToUpstream = Interlocked.Read(ref _bytesClientToUpstream),
        BytesUpstreamToClient = Interlocked.Read(ref _bytesUpstreamToClient),
        PerNic = _perNic
            .Select(kv => new UdpRelayNicStatistics
            {
                NicName = kv.Key,
                Flows = Interlocked.Read(ref kv.Value.Flows),
                BytesClientToUpstream = Interlocked.Read(ref kv.Value.BytesClientToUpstream),
                BytesUpstreamToClient = Interlocked.Read(ref kv.Value.BytesUpstreamToClient),
            })
            .OrderBy(n => n.NicName, StringComparer.Ordinal)
            .ToList(),
    };

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        Socket listener = _listener!;
        var buffer = new byte[_options.DatagramSize];
        EndPoint anyRemote = new IPEndPoint(
            _options.ListenEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await listener.ReceiveFromAsync(buffer, SocketFlags.None, anyRemote, ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                    // A transient receive error (e.g. a stray ICMP-driven reset) must not kill
                    // the loop; a short back-off keeps a persistent error from hot-spinning.
                    try { await Task.Delay(TransientReceiveBackoff, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                var client = (IPEndPoint)result.RemoteEndPoint;
                await DispatchAsync(client, buffer.AsMemory(0, result.ReceivedBytes), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task DispatchAsync(IPEndPoint client, ReadOnlyMemory<byte> datagram, CancellationToken ct)
    {
        if (!_flows.TryGetValue(client, out RelayFlow? flow))
        {
            flow = TryOpenFlow(client);
            if (flow is null) return; // rejected (cap) or bind failure — datagram dropped, already counted
        }

        try
        {
            int sent = await flow.Upstream.SendAsync(datagram, timeout: null, ct).ConfigureAwait(false);
            flow.Touch();
            Interlocked.Increment(ref _datagramsClientToUpstream);
            Interlocked.Add(ref _bytesClientToUpstream, sent);
            Interlocked.Add(ref flow.Nic.BytesClientToUpstream, sent);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Relay shutting down; leave teardown to DisposeAsync.
        }
        catch (Exception)
        {
            // The upstream send failed (flow broke or was swept concurrently): tear the flow
            // down so the next datagram from this client re-opens a fresh one.
            RemoveFlow(client, flow);
        }
    }

    /// <summary>
    /// Opens a new NIC-pinned flow for <paramref name="client"/>, or returns null when the
    /// concurrency cap is reached or the NIC-pinned bind fails (both counted, datagram dropped).
    /// Only the single-threaded receive loop calls this, so the cap check and insert are not
    /// racing another open.
    /// </summary>
    private RelayFlow? TryOpenFlow(IPEndPoint client)
    {
        if (Volatile.Read(ref _activeFlows) >= _options.MaxConcurrentFlows)
        {
            Interlocked.Increment(ref _flowsRejected);
            return null;
        }

        NicBinding binding = _selector.Select();
        NicAccumulator nic = _perNic.GetOrAdd(binding.NicName, static _ => new NicAccumulator());

        INicBoundDatagramFlow upstream;
        try
        {
            upstream = _binder.Bind(binding, _options.UpstreamEndPoint, id: (int)(Interlocked.Read(ref _flowsOpened) + 1));
        }
        catch (Exception)
        {
            // NIC-pinned bind failed: release the NIC slot and drop the datagram (fail-safe).
            _selector.Release(binding);
            Interlocked.Increment(ref _upstreamBindFailures);
            return null;
        }

        var flow = new RelayFlow(client, binding, nic, upstream);
        _flows[client] = flow;
        Interlocked.Increment(ref _activeFlows);
        Interlocked.Increment(ref _flowsOpened);
        Interlocked.Increment(ref nic.Flows);

        flow.PumpTask = RunUpstreamPumpAsync(flow, _cts.Token);
        Register(flow.PumpTask);
        return flow;
    }

    /// <summary>
    /// Copies datagrams coming back from the upstream on <paramref name="flow"/> to the
    /// originating client via the shared listen socket. Runs until the flow is closed (by a
    /// sweep, by relay shutdown, or by an upstream receive failure).
    /// </summary>
    private async Task RunUpstreamPumpAsync(RelayFlow flow, CancellationToken ct)
    {
        var buffer = new byte[_options.DatagramSize];
        Socket listener = _listener!;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try
                {
                    // No idle timeout here: idle teardown is the sweeper's job (it accounts for
                    // both directions). The receive ends when the flow socket is closed.
                    n = await flow.Upstream.ReceiveAsync(buffer, timeout: null, ct).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break; // flow closed by a sweep or by DisposeAsync
                }
                catch (OperationCanceledException)
                {
                    break; // relay shutting down
                }
                catch (Exception)
                {
                    break; // upstream receive failed — end pump; finally-block removes the flow
                }

                try
                {
                    await listener.SendToAsync(buffer.AsMemory(0, n), SocketFlags.None, flow.Client, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    break; // cannot reach the client — drop the flow
                }

                flow.Touch();
                Interlocked.Increment(ref _datagramsUpstreamToClient);
                Interlocked.Add(ref _bytesUpstreamToClient, n);
                Interlocked.Add(ref flow.Nic.BytesUpstreamToClient, n);
            }
        }
        finally
        {
            RemoveFlow(flow.Client, flow);
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(250, _options.IdleTimeout.TotalMilliseconds / 2));
        long idleMs = (long)_options.IdleTimeout.TotalMilliseconds;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
                long now = Environment.TickCount64;
                foreach (RelayFlow flow in _flows.Values)
                {
                    if (now - flow.LastActivityTick >= idleMs)
                        RemoveFlow(flow.Client, flow);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// Idempotently removes <paramref name="flow"/>: drops it from the map, releases its NIC
    /// slot, closes the upstream socket (which ends its pump) and decrements the active count.
    /// Safe to call from the receive loop, a pump's finally, the sweeper and DisposeAsync.
    /// </summary>
    private void RemoveFlow(IPEndPoint client, RelayFlow flow)
    {
        if (Interlocked.Exchange(ref flow.Removed, 1) != 0) return;

        _flows.TryRemove(new KeyValuePair<IPEndPoint, RelayFlow>(client, flow));
        _selector.Release(flow.Binding);
        Interlocked.Decrement(ref _activeFlows);
        flow.Upstream.Close();
    }

    private void Register(Task task)
    {
        _pumpTasks[task] = 0;
        _ = task.ContinueWith(
            static (t, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(t, out _),
            _pumpTasks, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void TryDisableUdpConnReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // SIO_UDP_CONNRESET (0x9800000C): stop ICMP port-unreachable surfacing as a reset.
            socket.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null);
        }
        catch (Exception)
        {
            // Best-effort; not all platforms/stacks support it.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* already disposed */ }

        _listener?.Dispose();

        if (_receiveLoop is { } rx)
        {
            try { await rx.ConfigureAwait(false); }
            catch (Exception) { /* ended by cancellation */ }
        }
        if (_sweepLoop is { } sweep)
        {
            try { await sweep.ConfigureAwait(false); }
            catch (Exception) { /* ended by cancellation */ }
        }

        // Close every remaining flow (ends its pump), then drain the pump tasks before
        // disposing the shared primitives.
        foreach (RelayFlow flow in _flows.Values)
            RemoveFlow(flow.Client, flow);

        Task[] inFlight = _pumpTasks.Keys.ToArray();
        if (inFlight.Length > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(DrainTimeout).ConfigureAwait(false); }
            catch (Exception) { /* drain timed out or a pump faulted on cancellation */ }
        }

        _cts.Dispose();
    }

    /// <summary>A single relayed UDP flow: one client endpoint pinned to one upstream NIC flow.</summary>
    private sealed class RelayFlow
    {
        public RelayFlow(IPEndPoint client, NicBinding binding, NicAccumulator nic, INicBoundDatagramFlow upstream)
        {
            Client = client;
            Binding = binding;
            Nic = nic;
            Upstream = upstream;
            LastActivityTick = Environment.TickCount64;
        }

        public IPEndPoint Client { get; }
        public NicBinding Binding { get; }
        public NicAccumulator Nic { get; }
        public INicBoundDatagramFlow Upstream { get; }
        public Task? PumpTask { get; set; }

        public int Removed; // 0 = live, 1 = removed (Interlocked)
        private long _lastActivityTick;
        public long LastActivityTick { get => Volatile.Read(ref _lastActivityTick); private set => Volatile.Write(ref _lastActivityTick, value); }

        public void Touch() => LastActivityTick = Environment.TickCount64;
    }

    /// <summary>Mutable per-NIC byte/flow accumulators (fields are interlocked at the call sites).</summary>
    private sealed class NicAccumulator
    {
        public long Flows;
        public long BytesClientToUpstream;
        public long BytesUpstreamToClient;
    }
}
