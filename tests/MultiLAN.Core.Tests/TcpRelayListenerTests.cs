using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Relay;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Real-socket loopback integration tests for <see cref="TcpRelayListener"/>: the listen
/// side accepts connections and relays them upstream through the NIC-pinned engine.
/// Egress-NIC pinning cannot be verified on loopback (see ADR 0002/0003 and the real-machine
/// acceptance gate); these tests exercise the relay data path, half-close, cancellation,
/// timeout, concurrency limit and upstream-failure cleanup.
/// </summary>
public class TcpRelayListenerTests
{
    private static NicBinding LoopbackNic(string name = "loopback") => new(name, IPAddress.Loopback, 0);

    private static ConnectionEngine LoopbackEngine(EngineOptions? options = null) =>
        new(new[] { LoopbackNic() }, options);

    private static async Task<Socket> ConnectClientAsync(IPEndPoint endPoint, CancellationToken ct = default)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(endPoint, ct).ConfigureAwait(false);
        return socket;
    }

    [Fact]
    public async Task Relay_ForwardsBytesToUpstream_AndEchoesBack()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, echo.Port));
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);

        var payload = new byte[8192];
        Random.Shared.NextBytes(payload);
        await client.SendAsync(payload, SocketFlags.None);

        var received = new byte[payload.Length];
        int read = 0;
        while (read < received.Length)
        {
            int n = await client.ReceiveAsync(received.AsMemory(read), SocketFlags.None);
            Assert.True(n > 0, "relay closed before the full echo returned");
            read += n;
        }

        Assert.Equal(payload, received);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        TcpRelayStatistics stats = relay.Snapshot();
        while (stats.BytesClientToUpstream < payload.Length && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            stats = relay.Snapshot();
        }
        Assert.Equal(1, stats.AcceptedConnections);
        Assert.Equal(payload.Length, stats.BytesClientToUpstream);
        Assert.Equal(payload.Length, stats.BytesUpstreamToClient);
    }

    [Fact]
    public async Task Relay_PropagatesClientHalfClose_AndDrainsUpstreamReply()
    {
        // Upstream reads the request to EOF, then replies and closes. This only works if the
        // relay propagates the client's FIN to the upstream (ShutdownSend) rather than only
        // tearing the whole connection down.
        await using var upstream = new RequestResponseServer(reply: "RESPONSE");
        await using var engine = LoopbackEngine();

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, upstream.Port));
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);
        byte[] request = System.Text.Encoding.ASCII.GetBytes("REQUEST");
        await client.SendAsync(request, SocketFlags.None);
        client.Shutdown(SocketShutdown.Send); // half-close: signal request complete

        var buffer = new byte[64];
        int total = 0;
        while (true)
        {
            int n = await client.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None);
            if (n == 0) break; // upstream reply drained and relay closed the client side
            total += n;
        }

        Assert.Equal("RESPONSE", System.Text.Encoding.ASCII.GetString(buffer, 0, total));
    }

    [Fact]
    public async Task Relay_ClosesInboundSocket_WhenUpstreamConnectFails()
    {
        // Upstream is a closed port: the engine's open fails on every attempt. The relay
        // must close the accepted inbound socket (client sees EOF) and count a failure.
        int deadPort = FreePort();
        await using var engine = LoopbackEngine(new EngineOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            MaxConnectAttempts = 1,
        });

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, deadPort));
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);

        // The relay should close our socket once the upstream open fails.
        var buffer = new byte[16];
        int n = await client.ReceiveAsync(buffer, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n); // EOF: inbound socket was closed, not leaked

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (relay.Snapshot().UpstreamConnectFailures == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(1, relay.Snapshot().UpstreamConnectFailures);
    }

    [Fact]
    public async Task Relay_IdleTimeout_TearsDownStalledConnection()
    {
        // Upstream accepts and then goes silent; the client also sends nothing. With an idle
        // timeout the relay must tear the connection down rather than hang forever.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        int upstreamPort = ((IPEndPoint)silent.LocalEndpoint).Port;

        await using var engine = LoopbackEngine();
        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, upstreamPort),
            idleTimeout: TimeSpan.FromMilliseconds(300));
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);

        // Neither side sends anything; the idle timeout should fire and close the client.
        var buffer = new byte[16];
        int n = await client.ReceiveAsync(buffer, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task Relay_BoundsConcurrency_ToMaxConcurrentConnections()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, echo.Port),
            maxConcurrentConnections: 2);
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        // Open 5 clients that each send a byte and keep the connection open.
        var clients = new List<Socket>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                Socket c = await ConnectClientAsync(relay.ListenEndPoint);
                clients.Add(c);
                await c.SendAsync(new byte[] { 1 }, SocketFlags.None);
            }

            // Give the relay time to accept everything it is willing to. The echo upstream
            // keeps both admitted relays alive (neither side closes), so the active count
            // settles at exactly the cap while the remaining 3 clients wait in the backlog.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (relay.Snapshot().ActiveConnections < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            await Task.Delay(300); // give any over-admission a chance to show up

            Assert.Equal(2, relay.Snapshot().ActiveConnections);
        }
        finally
        {
            foreach (Socket c in clients) c.Dispose();
        }
    }

    [Fact]
    public async Task Relay_DrainsActiveConnections_OnDispose()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, echo.Port));
        var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);
        await client.SendAsync(new byte[] { 1 }, SocketFlags.None);
        var one = new byte[1];
        await client.ReceiveAsync(one, SocketFlags.None); // relay is live

        await relay.DisposeAsync(); // cancels in-flight relays and stops accepting

        // The client's connection is torn down.
        int n = await client.ReceiveAsync(new byte[16], SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task Dispose_WhileUpstreamConnecting_DrainsInFlightRelayTask()
    {
        // P2-1 regression: a relay whose upstream open is still in flight (and unwinds slowly
        // after cancellation) must be awaited by DisposeAsync before _cts / _slots are
        // disposed. We assert DisposeAsync blocks for the relay task's unwind, which proves
        // the drain (and thereby that _slots.Release() cannot hit a disposed SemaphoreSlim).
        var connector = new SlowCancelConnector(unwindDelay: TimeSpan.FromMilliseconds(600));
        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null, connector);

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, 9)); // upstream irrelevant: connector intercepts
        var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);
        await connector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); // upstream open is in flight

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await relay.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();

        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(400),
            $"DisposeAsync returned in {sw.ElapsedMilliseconds} ms without draining the in-flight relay task");
    }

    [Fact]
    public async Task Relay_IdleTimeout_TearsDownWhenUpstreamSendBlocks()
    {
        // P2-2 regression: a client that floods bytes into a relay whose upstream never reads
        // but keeps sending (heartbeats) must still be torn down by the relay's own idle
        // timeout on the UPSTREAM SEND path — with no EngineOptions.OperationTimeout set.
        await using var upstream = new HeartbeatNoReadServer(heartbeatInterval: TimeSpan.FromMilliseconds(100));
        await using var engine = LoopbackEngine(); // no OperationTimeout: idle timeout is relay-owned

        var options = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, upstream.Port),
            bufferSize: TcpRelayOptions.MinBufferSize,
            idleTimeout: TimeSpan.FromMilliseconds(500));
        await using var relay = new TcpRelayListener(options, engine);
        relay.Start();

        using Socket client = await ConnectClientAsync(relay.ListenEndPoint);

        // Flood the relay so its upstream send buffer fills and the send blocks (the upstream
        // never reads). Run in the background: our own send will also block once the pipe fills.
        var floodCts = new CancellationTokenSource();
        var payload = new byte[64 * 1024];
        Task flood = Task.Run(async () =>
        {
            try { while (!floodCts.IsCancellationRequested) await client.SendAsync(payload, SocketFlags.None, floodCts.Token); }
            catch { /* relay/socket torn down or cancelled */ }
        });

        // The relay must tear the connection down within a few idle windows despite the
        // upstream's heartbeats resetting the opposite direction's timer. A clean EOF (0)
        // or a reset (SocketException) both mean the relay closed the client side.
        var buffer = new byte[64];
        try
        {
            int n = await client.ReceiveAsync(buffer, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(8));
            while (n > 0) // drain any buffered heartbeat bytes first
                n = await client.ReceiveAsync(buffer, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(0, n);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            // connection reset by the relay teardown — also an acceptable "closed"
        }

        floodCts.Cancel();
        await flood;

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (relay.Snapshot().ActiveConnections > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(0, relay.Snapshot().ActiveConnections);
    }

    [Fact]
    public void Options_RejectNonLoopbackListen_ByDefault()
    {
        var ex = Assert.Throws<ArgumentException>(() => TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Parse("192.168.1.50"), 9000),
            new IPEndPoint(IPAddress.Loopback, 80)));
        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);

        // The same address is accepted only with the explicit opt-in.
        TcpRelayOptions ok = TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Parse("192.168.1.50"), 9000),
            new IPEndPoint(IPAddress.Loopback, 80),
            allowNonLoopbackListen: true);
        Assert.True(ok.AllowNonLoopbackListen);
    }

    [Theory]
    [InlineData(70000, 80, 1, TcpRelayOptions.DefaultBufferSize)]  // listen port out of range
    [InlineData(9000, 0, 1, TcpRelayOptions.DefaultBufferSize)]    // upstream port 0 invalid
    [InlineData(9000, 80, 0, TcpRelayOptions.DefaultBufferSize)]   // maxConcurrent 0 invalid
    [InlineData(9000, 80, 1, 1)]                                   // buffer too small
    public void Options_RejectOutOfRangeValues(int listenPort, int upstreamPort, int maxConns, int buffer)
    {
        Assert.ThrowsAny<ArgumentException>(() => TcpRelayOptions.Create(
            new IPEndPoint(IPAddress.Loopback, listenPort),
            new IPEndPoint(IPAddress.Loopback, upstreamPort),
            maxConcurrentConnections: maxConns,
            bufferSize: buffer));
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

/// <summary>
/// An <see cref="INicBoundConnector"/> whose connect never completes until cancelled, then
/// unwinds slowly (simulating a cancelled overlapped connect that completes asynchronously
/// via IOCP). Used to exercise "dispose while the upstream open is in flight" (P2-1).
/// </summary>
internal sealed class SlowCancelConnector : INicBoundConnector
{
    private readonly TimeSpan _unwindDelay;

    public SlowCancelConnector(TimeSpan unwindDelay) => _unwindDelay = unwindDelay;

    /// <summary>Completes once <see cref="ConnectAsync"/> has been entered (the open is in flight).</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await Task.Delay(_unwindDelay, CancellationToken.None).ConfigureAwait(false); // slow unwind
            throw;
        }
        throw new InvalidOperationException("unreachable");
    }
}

/// <summary>
/// Accepts a connection, never reads from it, and sends a 1-byte heartbeat at a fixed
/// interval. Used to prove the relay's upstream-send idle timeout fires even while the
/// opposite (upstream→client) direction stays active (P2-2).
/// </summary>
internal sealed class HeartbeatNoReadServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _interval;

    public HeartbeatNoReadServer(TimeSpan heartbeatInterval)
    {
        _interval = heartbeatInterval;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HeartbeatAsync(socket));
            }
        }
        catch (Exception) { /* listener stopped */ }
    }

    private async Task HeartbeatAsync(Socket socket)
    {
        var one = new byte[1];
        try
        {
            using (socket)
            {
                while (!_cts.IsCancellationRequested)
                {
                    await socket.SendAsync(one, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                    await Task.Delay(_interval, _cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) { /* client gone */ }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Accepts a connection, reads the request until EOF, then sends a reply and closes.</summary>
internal sealed class RequestResponseServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _reply;

    public RequestResponseServer(string reply)
    {
        _reply = System.Text.Encoding.ASCII.GetBytes(reply);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(socket));
            }
        }
        catch (Exception) { /* listener stopped */ }
    }

    private async Task HandleAsync(Socket socket)
    {
        var buffer = new byte[4096];
        try
        {
            using (socket)
            {
                while (true)
                {
                    int n = await socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                    if (n == 0) break; // request complete (client half-closed via the relay)
                }
                int sent = 0;
                while (sent < _reply.Length)
                    sent += await socket.SendAsync(_reply.AsMemory(sent), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                socket.Shutdown(SocketShutdown.Send);
            }
        }
        catch (Exception) { /* client gone */ }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
