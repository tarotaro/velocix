using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy.Server;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Real-socket loopback integration tests for <see cref="ForwardProxyServer"/>: a client
/// speaks HTTP CONNECT or SOCKS5 to the local proxy, which opens the client-requested
/// destination through the NIC-pinned engine and relays opaquely. Egress-NIC pinning cannot
/// be verified on loopback (ADR 0002/0003 and the real-machine acceptance gate); these tests
/// exercise the handshake, exclusion policy, DNS seam, upstream-failure replies, the tunnel
/// data path and teardown. The destination policy is opened to loopback for the happy-path
/// tests (the only destination reachable in-process).
/// </summary>
public class ForwardProxyServerTests
{
    private static ConnectionEngine LoopbackEngine(EngineOptions? options = null) =>
        new(new[] { new NicBinding("loopback", IPAddress.Loopback, 0) }, options);

    private static ForwardProxyOptions LoopbackAllowedOptions(ProxyDestinationPolicy? policy = null) =>
        ForwardProxyOptions.Create(
            new IPEndPoint(IPAddress.Loopback, 0),
            policy: policy ?? new ProxyDestinationPolicy(allowLoopback: true));

    private static async Task<Socket> ConnectAsync(IPEndPoint endPoint)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(endPoint).ConfigureAwait(false);
        return socket;
    }

    // ---- HTTP CONNECT ----

    [Fact]
    public async Task HttpConnect_TunnelsToUpstream_AndEchoes()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        string status = await HttpConnectAsync(client, $"127.0.0.1:{echo.Port}");
        Assert.StartsWith("HTTP/1.1 200", status);

        await AssertEchoRoundtripAsync(client);

        ForwardProxyStatistics stats = await WaitForAsync(proxy, s => s.TunnelsEstablished == 1);
        Assert.Equal(1, stats.AcceptedConnections);
        Assert.Equal(1, stats.TunnelsEstablished);
        Assert.Equal(0, stats.RejectedHandshakes);
        Assert.Equal(0, stats.UpstreamConnectFailures);
    }

    [Fact]
    public async Task HttpConnect_PolicyRefusesExcludedDestination_Returns403()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        // Default policy excludes loopback, so the loopback echo server is refused.
        await using var proxy = new ForwardProxyServer(
            ForwardProxyOptions.Create(new IPEndPoint(IPAddress.Loopback, 0)), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        string status = await HttpConnectAsync(client, $"127.0.0.1:{echo.Port}");
        Assert.StartsWith("HTTP/1.1 403", status);

        ForwardProxyStatistics stats = await WaitForAsync(proxy, s => s.PolicyRefusals == 1);
        Assert.Equal(1, stats.PolicyRefusals);
        Assert.Equal(0, stats.TunnelsEstablished);
    }

    [Fact]
    public async Task HttpConnect_UpstreamUnreachable_Returns502()
    {
        int deadPort = FreePort();
        await using var engine = LoopbackEngine(new EngineOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            MaxConnectAttempts = 1,
        });
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        string status = await HttpConnectAsync(client, $"127.0.0.1:{deadPort}");
        Assert.StartsWith("HTTP/1.1 502", status);

        ForwardProxyStatistics stats = await WaitForAsync(proxy, s => s.UpstreamConnectFailures == 1);
        Assert.Equal(1, stats.UpstreamConnectFailures);
        Assert.Equal(0, stats.TunnelsEstablished);
    }

    [Fact]
    public async Task HttpConnect_AntiLoop_RefusesOwnListenerEndpoint()
    {
        await using var engine = LoopbackEngine();
        // Loopback is allowed by policy, so only the anti-loop guard can stop a self-dial.
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        string status = await HttpConnectAsync(client, $"127.0.0.1:{proxy.ListenEndPoint.Port}");
        Assert.StartsWith("HTTP/1.1 403", status);

        ForwardProxyStatistics stats = await WaitForAsync(proxy, s => s.PolicyRefusals == 1);
        Assert.Equal(1, stats.PolicyRefusals);
    }

    // ---- SOCKS5 ----

    [Fact]
    public async Task Socks5_Ipv4Literal_TunnelsToUpstream_AndEchoes()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        byte reply = await Socks5ConnectIpv4Async(client, IPAddress.Loopback, echo.Port);
        Assert.Equal(0x00, reply); // succeeded

        await AssertEchoRoundtripAsync(client);
        ForwardProxyStatistics stats = await WaitForAsync(proxy, s => s.TunnelsEstablished == 1);
        Assert.Equal(1, stats.TunnelsEstablished);
    }

    [Fact]
    public async Task Socks5_DomainName_ResolvesViaInjectedResolver_AndTunnels()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        // DNS seam maps the requested name to loopback (VELOCIX never hijacks real DNS; this is
        // the testability seam). Policy allows loopback so the resolved address is dialed.
        Task<IPAddress[]> Resolver(string host, CancellationToken ct) =>
            Task.FromResult(host == "echo.internal.test" ? new[] { IPAddress.Loopback } : Array.Empty<IPAddress>());

        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine, Resolver);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        byte reply = await Socks5ConnectDomainAsync(client, "echo.internal.test", echo.Port);
        Assert.Equal(0x00, reply);

        await AssertEchoRoundtripAsync(client);
        await WaitForAsync(proxy, s => s.TunnelsEstablished == 1);
    }

    [Fact]
    public async Task Socks5_PolicyRefused_ReturnsNotAllowed()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        await using var proxy = new ForwardProxyServer(
            ForwardProxyOptions.Create(new IPEndPoint(IPAddress.Loopback, 0)), engine); // default excludes loopback
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        byte reply = await Socks5ConnectIpv4Async(client, IPAddress.Loopback, echo.Port);
        Assert.Equal(0x02, reply); // connection not allowed by ruleset

        await WaitForAsync(proxy, s => s.PolicyRefusals == 1);
    }

    [Fact]
    public async Task Socks5_WithoutNoAuthMethod_IsRejected()
    {
        await using var engine = LoopbackEngine();
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        // Offer only GSSAPI (0x01) — the server supports no-auth only.
        await client.SendAsync(new byte[] { 0x05, 0x01, 0x01 }, SocketFlags.None);

        var reply = new byte[2];
        await ReadExactAsync(client, reply, 2);
        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0xFF, reply[1]); // no acceptable methods

        await WaitForAsync(proxy, s => s.RejectedHandshakes == 1);
    }

    // ---- Misc ----

    [Fact]
    public async Task UnknownHandshake_IsRejected_AndSocketClosed()
    {
        await using var engine = LoopbackEngine();
        await using var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        await client.SendAsync(new byte[] { 0x00, 0x01, 0x02, 0x03 }, SocketFlags.None); // neither 0x05 nor 'C'

        int n = await client.ReceiveAsync(new byte[16], SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n); // server closed the connection

        await WaitForAsync(proxy, s => s.RejectedHandshakes == 1);
    }

    [Fact]
    public async Task Dispose_TearsDownActiveTunnel()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = LoopbackEngine();
        var proxy = new ForwardProxyServer(LoopbackAllowedOptions(), engine);
        proxy.Start();

        using Socket client = await ConnectAsync(proxy.ListenEndPoint);
        string status = await HttpConnectAsync(client, $"127.0.0.1:{echo.Port}");
        Assert.StartsWith("HTTP/1.1 200", status);
        await AssertEchoRoundtripAsync(client);

        await proxy.DisposeAsync();

        int n = await client.ReceiveAsync(new byte[16], SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n); // tunnel torn down on dispose
    }

    [Fact]
    public void Options_RejectNonLoopbackListen_ByDefault()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            ForwardProxyOptions.Create(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 8080)));
        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);

        ForwardProxyOptions ok = ForwardProxyOptions.Create(
            new IPEndPoint(IPAddress.Parse("192.168.1.50"), 8080), allowNonLoopbackListen: true);
        Assert.True(ok.AllowNonLoopbackListen);
    }

    [Theory]
    [InlineData(70000, 1, ForwardProxyOptions.DefaultBufferSize)] // listen port out of range
    [InlineData(8080, 0, ForwardProxyOptions.DefaultBufferSize)]  // maxConns 0
    [InlineData(8080, 1, 1)]                                      // buffer too small
    public void Options_RejectOutOfRangeValues(int listenPort, int maxConns, int buffer)
    {
        Assert.ThrowsAny<ArgumentException>(() => ForwardProxyOptions.Create(
            new IPEndPoint(IPAddress.Loopback, listenPort),
            maxConcurrentConnections: maxConns,
            bufferSize: buffer));
    }

    // ---- client-side protocol helpers ----

    private static async Task<string> HttpConnectAsync(Socket socket, string authority)
    {
        string request = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(request), SocketFlags.None);

        // Read status line + headers up to CRLFCRLF.
        var buffer = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            int n = await socket.ReceiveAsync(one, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
            if (n == 0) throw new IOException("proxy closed before a complete HTTP response");
            buffer.Add(one[0]);
            int c = buffer.Count;
            if (c >= 4 && buffer[c - 4] == '\r' && buffer[c - 3] == '\n' && buffer[c - 2] == '\r' && buffer[c - 1] == '\n')
                break;
        }
        string block = Encoding.ASCII.GetString(buffer.ToArray());
        int lineEnd = block.IndexOf("\r\n", StringComparison.Ordinal);
        return lineEnd >= 0 ? block[..lineEnd] : block;
    }

    private static async Task<byte> Socks5ConnectIpv4Async(Socket socket, IPAddress ip, int port)
    {
        await socket.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, SocketFlags.None);
        var method = new byte[2];
        await ReadExactAsync(socket, method, 2);
        Assert.Equal(0x05, method[0]);
        Assert.Equal(0x00, method[1]);

        byte[] addr = ip.GetAddressBytes();
        var req = new byte[4 + addr.Length + 2];
        req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x01;
        Array.Copy(addr, 0, req, 4, addr.Length);
        req[^2] = (byte)(port >> 8);
        req[^1] = (byte)(port & 0xFF);
        await socket.SendAsync(req, SocketFlags.None);

        return await ReadSocksReplyCodeAsync(socket);
    }

    private static async Task<byte> Socks5ConnectDomainAsync(Socket socket, string host, int port)
    {
        await socket.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, SocketFlags.None);
        var method = new byte[2];
        await ReadExactAsync(socket, method, 2);
        Assert.Equal(0x00, method[1]);

        byte[] hostBytes = Encoding.ASCII.GetBytes(host);
        var req = new byte[4 + 1 + hostBytes.Length + 2];
        req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03;
        req[4] = (byte)hostBytes.Length;
        Array.Copy(hostBytes, 0, req, 5, hostBytes.Length);
        req[^2] = (byte)(port >> 8);
        req[^1] = (byte)(port & 0xFF);
        await socket.SendAsync(req, SocketFlags.None);

        return await ReadSocksReplyCodeAsync(socket);
    }

    private static async Task<byte> ReadSocksReplyCodeAsync(Socket socket)
    {
        var head = new byte[4]; // VER REP RSV ATYP
        await ReadExactAsync(socket, head, 4);
        int boundLen = head[3] switch { 0x01 => 4, 0x04 => 16, 0x03 => await ReadDomainLenAsync(socket), _ => 0 };
        var tail = new byte[boundLen + 2];
        await ReadExactAsync(socket, tail, tail.Length);
        return head[1];
    }

    private static async Task<int> ReadDomainLenAsync(Socket socket)
    {
        var b = new byte[1];
        await ReadExactAsync(socket, b, 1);
        return b[0];
    }

    private static async Task AssertEchoRoundtripAsync(Socket client)
    {
        var payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        await client.SendAsync(payload, SocketFlags.None);

        var received = new byte[payload.Length];
        await ReadExactAsync(client, received, received.Length);
        Assert.Equal(payload, received);
    }

    private static async Task ReadExactAsync(Socket socket, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = await socket.ReceiveAsync(buffer.AsMemory(read, count - read), SocketFlags.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (n == 0) throw new IOException($"peer closed after {read}/{count} bytes");
            read += n;
        }
    }

    private static async Task<ForwardProxyStatistics> WaitForAsync(ForwardProxyServer proxy, Func<ForwardProxyStatistics, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        ForwardProxyStatistics stats = proxy.Snapshot();
        while (!predicate(stats) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            stats = proxy.Snapshot();
        }
        Assert.True(predicate(stats), "statistics predicate was not satisfied within the timeout");
        return stats;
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
