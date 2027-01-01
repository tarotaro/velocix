using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Engine;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Loopback-only local forward proxy for browsers and other proxy-aware apps (VELO-29,
/// docs/adr/0010). One port speaks SOCKS5 and HTTP CONNECT / plain HTTP (auto-detected).
/// Each new proxied TCP connection is judged by <see cref="DestinationPolicy"/>:
/// <list type="bullet">
///   <item><b>Accelerate</b>: opened through the injected <see cref="ConnectionEngine"/>, so it is
///   pinned to one physical NIC (bind + IP_UNICAST_IF) and new connections are distributed across
///   NICs by the engine's strategy. An established connection never moves to another NIC.</item>
///   <item><b>Direct</b>: opened with an unbound socket, i.e. routed exactly as Windows would route it
///   without VELOCIX (VPN / Tailscale / LAN / IPv6-without-binding go here).</item>
///   <item><b>Reject</b>: proxy loops only.</item>
/// </list>
/// TLS is never terminated or inspected: after the handshake bytes are relayed opaquely. The
/// proxy changes no Windows setting (system proxy, routes, DNS, adapters); a client uses it only
/// when explicitly configured to, and stopping the proxy affects only those clients.
/// The engine is not owned (caller disposes it).
/// </summary>
public sealed class LocalProxyServer : IAsyncDisposable
{
    /// <summary><see cref="ProxyConnectionRecord.Error"/> of a tunnel closed by <see cref="LocalProxyOptions.IdleTimeout"/>.</summary>
    public const string IdleTimeoutError = "idle timeout: no data in either direction";

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TransientAcceptBackoff = TimeSpan.FromMilliseconds(50);

    private readonly LocalProxyOptions _options;
    private readonly ConnectionEngine _engine;
    private readonly Func<IPEndPoint, DestinationPolicy> _policyFactory;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolver;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _tasks = new();
    private readonly ConcurrentDictionary<string, NicCounters> _perNic = new(StringComparer.Ordinal);

    private DestinationPolicy? _policy;
    private Socket? _listener;
    private IPEndPoint? _bound;
    private Task? _acceptLoop;
    private int _started;
    private int _disposed;

    private long _nextId;
    private long _accepted;
    private int _active;
    private long _accelerated;
    private long _direct;
    private long _fallback;
    private long _rejected;
    private long _failed;
    private long _directUp;
    private long _directDown;

    /// <param name="options">Validated proxy options.</param>
    /// <param name="engine">NIC-pinned engine used for accelerated connections (not owned).</param>
    /// <param name="policyFactory">
    /// Builds the destination policy once the actual listen endpoint is known (needed for loop
    /// prevention when port 0 was configured).
    /// </param>
    /// <param name="resolver">Host-name resolver; default: the OS resolver (<see cref="Dns"/>). Never changes DNS settings.</param>
    public LocalProxyServer(
        LocalProxyOptions options,
        ConnectionEngine engine,
        Func<IPEndPoint, DestinationPolicy> policyFactory,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _policyFactory = policyFactory ?? throw new ArgumentNullException(nameof(policyFactory));
        _resolver = resolver ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _slots = new SemaphoreSlim(options.MaxConcurrentConnections, options.MaxConcurrentConnections);
    }

    /// <summary>Raised once per finished connection (opt-in logging). Handlers must be fast and must not throw.</summary>
    public event Action<ProxyConnectionRecord>? ConnectionCompleted;

    public IPEndPoint ListenEndPoint => _bound ?? _options.ListenEndPoint;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The proxy has already been started.");

        var listener = new Socket(_options.ListenEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Exclusive: another process must not be able to hijack the port.
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            listener.Bind(_options.ListenEndPoint);
            listener.Listen(256);
        }
        catch
        {
            listener.Dispose();
            Interlocked.Exchange(ref _started, 0);
            throw;
        }

        _listener = listener;
        _bound = (IPEndPoint)listener.LocalEndPoint!;
        _policy = _policyFactory(_bound);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public LocalProxyStatistics Snapshot() => new()
    {
        Accepted = Interlocked.Read(ref _accepted),
        Active = Volatile.Read(ref _active),
        Accelerated = Interlocked.Read(ref _accelerated),
        Direct = Interlocked.Read(ref _direct),
        FallbackToDirect = Interlocked.Read(ref _fallback),
        Rejected = Interlocked.Read(ref _rejected),
        Failed = Interlocked.Read(ref _failed),
        DirectBytesUp = Interlocked.Read(ref _directUp),
        DirectBytesDown = Interlocked.Read(ref _directDown),
        PerNic = _perNic.Values
            .Select(c => new LocalProxyNicStatistics(c.Name, Interlocked.Read(ref c.Connections), Volatile.Read(ref c.Active),
                Interlocked.Read(ref c.BytesUp), Interlocked.Read(ref c.BytesDown)))
            .OrderBy(n => n.NicName, StringComparer.Ordinal)
            .ToList(),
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
                Task task = RunAsync(client, ct);
                _tasks[task] = 0;
                _ = task.ContinueWith(static (t, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(t, out _),
                    _tasks, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task RunAsync(Socket client, CancellationToken ct)
    {
        try
        {
            await HandleAsync(client, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // HandleAsync records its own outcome; never let one connection fault the server.
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            try { _slots.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task HandleAsync(Socket client, CancellationToken shutdown)
    {
        long id = Interlocked.Increment(ref _nextId);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Stopwatch sw = Stopwatch.StartNew();

        ProxyRequest? request = null;
        ProxyClientProtocol? protocol = null;
        Upstream? upstream = null;
        string route = "failed";
        string? reason = null, error = null;
        long up = 0, down = 0;

        try
        {
            client.NoDelay = true;

            using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
            {
                hsCts.CancelAfter(_options.HandshakeTimeout);
                using var ns = new NetworkStream(client, ownsSocket: false);
                try
                {
                    request = await ProxyRequestReader.ReadAsync(ns, hsCts.Token).ConfigureAwait(false);
                    protocol = request.Protocol;
                }
                catch (ProxyRequestException ex)
                {
                    protocol = ex.Protocol;
                    error = ex.Message;
                    if (protocol is { } p) await TrySendAsync(client, ProxyRequestReader.ErrorReply(p, ex.Failure)).ConfigureAwait(false);
                    return;
                }
                catch (Exception) when (!shutdown.IsCancellationRequested)
                {
                    error = "handshake timed out or client closed";
                    return;
                }
            }

            OpenResult open = await OpenUpstreamAsync(request, shutdown).ConfigureAwait(false);
            route = open.Route;
            reason = open.Reason;
            upstream = open.Upstream;
            if (upstream is null)
            {
                error = open.Error;
                await TrySendAsync(client, ProxyRequestReader.ErrorReply(request.Protocol, open.Failure)).ConfigureAwait(false);
                return;
            }

            NicCounters? nic = upstream.NicName is { } n
                ? _perNic.GetOrAdd(n, static name => new NicCounters(name))
                : null;
            if (nic is not null)
            {
                Interlocked.Increment(ref nic.Connections);
                Interlocked.Increment(ref nic.Active);
            }

            using var idle = new IdleWatchdog(_options.IdleTimeout, shutdown);
            try
            {
                byte[] success = ProxyRequestReader.SuccessReply(request.Protocol);
                if (success.Length > 0) await SendAllAsync(client, success, idle).ConfigureAwait(false);
                if (request.InitialUpstreamData.Length > 0)
                {
                    await upstream.SendAllAsync(request.InitialUpstreamData, idle).ConfigureAwait(false);
                    up += request.InitialUpstreamData.Length;
                    AddUp(nic, request.InitialUpstreamData.Length);
                }

                (long u, long d) = await PumpAsync(client, upstream, nic, idle).ConfigureAwait(false);
                up += u;
                down += d;
            }
            finally
            {
                if (idle.Expired) error = IdleTimeoutError;
                if (nic is not null) Interlocked.Decrement(ref nic.Active);
            }
        }
        finally
        {
            upstream?.Close();
            SafeClose(client);

            switch (route)
            {
                case "accelerated": Interlocked.Increment(ref _accelerated); break;
                case "direct": Interlocked.Increment(ref _direct); break;
                case "fallback-direct": Interlocked.Increment(ref _fallback); break;
                case "rejected": Interlocked.Increment(ref _rejected); break;
                default: Interlocked.Increment(ref _failed); break;
            }

            RaiseCompleted(new ProxyConnectionRecord
            {
                Id = id,
                StartedUtc = started,
                DurationMs = sw.Elapsed.TotalMilliseconds,
                Protocol = protocol?.ToString(),
                Host = request?.Host,
                Port = request?.Port ?? 0,
                RemoteAddress = upstream?.Remote?.ToString(),
                Route = route,
                Reason = reason,
                Nic = upstream?.NicName,
                BytesUp = up,
                BytesDown = down,
                Error = error,
            });
        }
    }

    private sealed record OpenResult(Upstream? Upstream, string Route, string? Reason, ProxyFailure Failure, string? Error);

    private async Task<OpenResult> OpenUpstreamAsync(ProxyRequest request, CancellationToken ct)
    {
        DestinationPolicy policy = _policy!;
        ProxyRouteResult? hostDecision = policy.EvaluateHost(request.Host);

        IPAddress[] addresses;
        if (IPAddress.TryParse(request.Host, out IPAddress? literal))
        {
            addresses = new[] { DestinationPolicy.Normalize(literal) };
        }
        else
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(_options.DnsTimeout);
                addresses = (await _resolver(request.Host, dnsCts.Token).ConfigureAwait(false))
                    .Select(DestinationPolicy.Normalize).Distinct().ToArray();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return new OpenResult(null, "failed", "dns-failed", ProxyFailure.HostUnreachable, $"DNS resolution failed: {ex.GetType().Name}");
            }
            if (addresses.Length == 0)
                return new OpenResult(null, "failed", "dns-empty", ProxyFailure.HostUnreachable, "DNS returned no addresses");
        }

        var decisions = addresses.Select(a => (Address: a, Result: policy.Evaluate(new IPEndPoint(a, request.Port)))).ToList();
        if (decisions.FirstOrDefault(d => d.Result.Decision == ProxyRouteDecision.Reject) is { Result: { } rejected })
            return new OpenResult(null, "rejected", rejected.Reason, ProxyFailure.NotAllowed, "destination is the proxy itself (loop)");

        string route = "direct";
        string reason = hostDecision?.Reason ?? decisions[0].Result.Reason;

        if (hostDecision is null)
        {
            var accelerate = decisions.Where(d => d.Result.Decision == ProxyRouteDecision.Accelerate).ToList();
            if (accelerate.Count > 0)
            {
                Exception? last = null;
                foreach (var (address, result) in accelerate)
                {
                    var remote = new IPEndPoint(address, request.Port);
                    try
                    {
                        EngineConnection conn = await _engine.OpenAsync(remote, ct).ConfigureAwait(false);
                        return new OpenResult(new Upstream(conn, remote), "accelerated", result.Reason, default, null);
                    }
                    catch (ConnectionOpenFailedException ex)
                    {
                        last = ex;
                    }
                }

                if (!_options.FallbackToDirect)
                    return new OpenResult(null, "failed", "all-nics-failed", ProxyFailure.ConnectionRefused,
                        $"all NIC-pinned attempts failed: {last?.GetType().Name}");
                route = "fallback-direct";
                reason = "all-nics-failed";
            }
        }

        Exception? directError = null;
        foreach (IPAddress address in addresses)
        {
            var remote = new IPEndPoint(address, request.Port);
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(_options.DirectConnectTimeout);
                await socket.ConnectAsync(remote, cts.Token).ConfigureAwait(false);
                socket.NoDelay = true;
                return new OpenResult(new Upstream(socket, remote), route, reason, default, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                directError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        return new OpenResult(null, "failed", reason, ProxyFailure.ConnectionRefused,
            $"direct connect failed: {directError?.GetType().Name}");
    }


    private async Task<(long Up, long Down)> PumpAsync(Socket client, Upstream upstream, NicCounters? nic, IdleWatchdog idle)
    {
        long up = 0, down = 0;

        async Task ClientToUpstream()
        {
            var buffer = new byte[_options.BufferSize];
            try
            {
                while (true)
                {
                    int n = await client.ReceiveAsync(buffer, SocketFlags.None, idle.Token).ConfigureAwait(false);
                    if (n == 0) { upstream.ShutdownSend(); return; }
                    idle.Touch();
                    await upstream.SendAllAsync(buffer.AsMemory(0, n), idle).ConfigureAwait(false);
                    up += n;
                    AddUp(nic, n);
                }
            }
            catch (Exception) { idle.Cancel(); }
        }

        async Task UpstreamToClient()
        {
            var buffer = new byte[_options.BufferSize];
            try
            {
                while (true)
                {
                    int n = await upstream.ReceiveAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (n == 0) { TryShutdownSend(client); return; }
                    idle.Touch();
                    await SendAllAsync(client, buffer.AsMemory(0, n), idle).ConfigureAwait(false);
                    down += n;
                    AddDown(nic, n);
                }
            }
            catch (Exception) { idle.Cancel(); }
        }

        await Task.WhenAll(ClientToUpstream(), UpstreamToClient()).ConfigureAwait(false);
        return (up, down);
    }

    private void AddUp(NicCounters? nic, long n)
    {
        if (nic is not null) Interlocked.Add(ref nic.BytesUp, n);
        else Interlocked.Add(ref _directUp, n);
    }

    private void AddDown(NicCounters? nic, long n)
    {
        if (nic is not null) Interlocked.Add(ref nic.BytesDown, n);
        else Interlocked.Add(ref _directDown, n);
    }

    private static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, IdleWatchdog idle)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent = await socket.SendAsync(data[offset..], SocketFlags.None, idle.Token).ConfigureAwait(false);
            if (sent <= 0) throw new IOException("peer accepted no bytes.");
            idle.Touch();
            offset += sent;
        }
    }

    internal static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent = await socket.SendAsync(data[offset..], SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0) throw new IOException("peer accepted no bytes.");
            offset += sent;
        }
    }

    private static async Task TrySendAsync(Socket socket, byte[] data)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAllAsync(socket, data, cts.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* client already gone */ }
    }

    private void RaiseCompleted(ProxyConnectionRecord record)
    {
        try { ConnectionCompleted?.Invoke(record); }
        catch (Exception) { /* logging must never break relaying */ }
    }

    private static void TryShutdownSend(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (Exception) { }
    }

    private static void SafeClose(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (Exception) { }
        socket.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        _listener?.Dispose();

        if (_acceptLoop is { } loop)
        {
            try { await loop.ConfigureAwait(false); }
            catch (Exception) { }
        }

        Task[] inFlight = _tasks.Keys.ToArray();
        if (inFlight.Length > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(DrainTimeout).ConfigureAwait(false); }
            catch (Exception) { }
        }

        _cts.Dispose();
        _slots.Dispose();
    }

    private sealed class NicCounters
    {
        public NicCounters(string name) => Name = name;
        public string Name { get; }
        public long Connections;
        public int Active;
        public long BytesUp;
        public long BytesDown;
    }

    /// <summary>Upstream side: either an engine (NIC-pinned) connection or a direct unbound socket.</summary>
    private sealed class Upstream
    {
        private readonly EngineConnection? _engine;
        private readonly Socket? _socket;

        public Upstream(EngineConnection engine, IPEndPoint remote)
        {
            _engine = engine;
            Remote = remote;
            NicName = engine.Binding.NicName;
        }

        public Upstream(Socket socket, IPEndPoint remote)
        {
            _socket = socket;
            Remote = remote;
        }

        public IPEndPoint Remote { get; }

        /// <summary>NIC the connection is pinned to; null for the direct path.</summary>
        public string? NicName { get; }

        public async Task<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) =>
            _engine is not null
                ? await _engine.ReceiveAsync(buffer, ct).ConfigureAwait(false)
                : await _socket!.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);

        public async Task SendAllAsync(ReadOnlyMemory<byte> data, IdleWatchdog idle)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int sent = _engine is not null
                    ? await _engine.SendAsync(data[offset..], idle.Token).ConfigureAwait(false)
                    : await _socket!.SendAsync(data[offset..], SocketFlags.None, idle.Token).ConfigureAwait(false);
                if (sent <= 0) throw new IOException("upstream accepted no bytes.");
                idle.Touch();
                offset += sent;
            }
        }

        public void ShutdownSend()
        {
            if (_engine is not null) _engine.ShutdownSend();
            else TryShutdownSend(_socket!);
        }

        public void Close()
        {
            if (_engine is not null) _engine.Close();
            else SafeClose(_socket!);
        }
    }

    /// <summary>
    /// Inactivity limit of one tunnel, shared by both directions (VELO-292): a transfer in either
    /// direction keeps the whole tunnel alive, so a long one-way download or upload is not cut.
    /// <see cref="Token"/> is cancelled on expiry, proxy shutdown, or <see cref="Cancel"/>.
    /// </summary>
    private sealed class IdleWatchdog : IDisposable
    {
        private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);

        private readonly CancellationTokenSource _cts;
        private readonly TimeSpan _idle;
        private readonly Timer? _timer;
        private long _lastTransfer = Stopwatch.GetTimestamp();
        private volatile bool _expired;

        public IdleWatchdog(TimeSpan? idle, CancellationToken shutdown)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            Token = _cts.Token;
            if (idle is not { } limit) return;
            _idle = limit;
            // Created disarmed so the callback cannot run before _timer is assigned.
            _timer = new Timer(static s => ((IdleWatchdog)s!).Check(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Arm(limit);
        }

        public CancellationToken Token { get; }

        /// <summary>True when the tunnel was ended because neither direction moved data for the limit.</summary>
        public bool Expired => _expired;

        /// <summary>Records that bytes were just received from or accepted by either peer.</summary>
        public void Touch() => Volatile.Write(ref _lastTransfer, Stopwatch.GetTimestamp());

        public void Cancel()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _cts.Dispose();
        }

        private void Check()
        {
            if (Token.IsCancellationRequested) return; // already ending for another reason
            TimeSpan remaining = _idle - Stopwatch.GetElapsedTime(Volatile.Read(ref _lastTransfer));
            if (remaining > TimeSpan.Zero)
            {
                Arm(remaining);
                return;
            }
            _expired = true;
            Cancel();
        }

        private void Arm(TimeSpan delay)
        {
            // Round up to the timer's millisecond resolution so a sub-millisecond rest does not spin.
            TimeSpan due = delay + TimeSpan.FromMilliseconds(1);
            try { _timer!.Change(due < MaxTimerDelay ? due : MaxTimerDelay, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { /* the tunnel ended meanwhile */ }
        }
    }
}
