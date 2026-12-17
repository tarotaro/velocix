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

            // Give the relay time to accept everything it is willing to.
            await Task.Delay(500);

            // At most 2 connections may be actively relayed at once; the rest are accepted
            // only as slots free up (they stay queued in the listen backlog).
            Assert.True(relay.Snapshot().ActiveConnections <= 2,
                $"active={relay.Snapshot().ActiveConnections} exceeded the limit of 2");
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
