using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy.Server;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Loopback integration tests for the VELO-29 local SOCKS5 / HTTP CONNECT proxy server.
/// Physical egress-NIC pinning cannot be verified on loopback; that is the real-machine gate
/// (NIC counters). These tests cover protocol handling, routing decisions, loop prevention,
/// fallback and per-NIC distribution bookkeeping.
/// </summary>
public class LocalProxyServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static NicBinding Nic(string name, int index = 0) => new(name, IPAddress.Loopback, index);

    private sealed class FakeRoute : IRouteInspector
    {
        private readonly int? _index;
        public FakeRoute(int? index) => _index = index;
        public int? GetBestInterfaceIndex(IPAddress destination) => _index;
    }

    private static LocalProxyServer StartProxy(
        ConnectionEngine engine,
        IReadOnlyList<NicBinding> bindings,
        bool builtIns = false,
        bool fallback = true,
        IRouteInspector? route = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        IReadOnlyList<string>? excludedHosts = null)
    {
        var options = LocalProxyOptions.Create(new IPEndPoint(IPAddress.Loopback, 0), fallbackToDirect: fallback);
        var proxy = new LocalProxyServer(options, engine, listen => new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = bindings,
            ProxyListenEndPoint = listen,
            UseBuiltInExclusions = builtIns,
            RouteInspector = route,
            ExcludedHostSuffixes = excludedHosts ?? Array.Empty<string>(),
        }), resolver);
        proxy.Start();
        return proxy;
    }

    private static async Task<Socket> ConnectAsync(IPEndPoint ep)
    {
        var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(ep);
        return s;
    }

    private static async Task<byte[]> ReadExactlyAsync(Socket s, int count)
    {
        var buf = new byte[count];
        int read = 0;
        using var cts = new CancellationTokenSource(Timeout);
        while (read < count)
        {
            int n = await s.ReceiveAsync(buf.AsMemory(read), SocketFlags.None, cts.Token);
            if (n == 0) throw new IOException($"closed after {read}/{count} bytes");
            read += n;
        }
        return buf;
    }

    private static async Task<string> ReadHttpHeadAsync(Socket s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(Timeout);
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await s.ReceiveAsync(one, SocketFlags.None, cts.Token);
            if (n == 0) break;
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    private static async Task<Socket> Socks5ConnectAsync(IPEndPoint proxy, string host, int port, byte cmd = 0x01)
    {
        Socket s = await ConnectAsync(proxy);
        await s.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, SocketFlags.None);
        Assert.Equal(new byte[] { 0x05, 0x00 }, await ReadExactlyAsync(s, 2));

        var req = new List<byte> { 0x05, cmd, 0x00 };
        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            req.Add(ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04);
            req.AddRange(ip.GetAddressBytes());
        }
        else
        {
            req.Add(0x03);
            req.Add((byte)host.Length);
            req.AddRange(Encoding.ASCII.GetBytes(host));
        }
        req.Add((byte)(port >> 8));
        req.Add((byte)port);
        await s.SendAsync(req.ToArray(), SocketFlags.None);
        return s;
    }

    private static async Task AssertEchoAsync(Socket s)
    {
        byte[] payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        await s.SendAsync(payload, SocketFlags.None);
        Assert.Equal(payload, await ReadExactlyAsync(s, payload.Length));
    }

    private static async Task<ProxyConnectionRecord> NextRecordAsync(TaskCompletionSource<ProxyConnectionRecord> tcs) =>
        await tcs.Task.WaitAsync(Timeout);

    [Fact]
    public async Task Socks5_IPv4Connect_IsAcceleratedThroughEngine_AndRelaysBytes()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port))
        {
            byte[] reply = await ReadExactlyAsync(s, 10);
            Assert.Equal(0x00, reply[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("accelerated", rec.Route);
        Assert.Equal("nicA", rec.Nic);
        Assert.Equal(4096, rec.BytesUp);
        Assert.Equal(4096, rec.BytesDown);
        LocalProxyNicStatistics nic = Assert.Single(proxy.Snapshot().PerNic);
        Assert.Equal(1, nic.Connections);
    }

    [Fact]
    public async Task Socks5_DomainName_IsResolvedByProxy()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        string? asked = null;
        await using var proxy = StartProxy(engine, bindings, resolver: (h, _) =>
        {
            asked = h;
            return Task.FromResult(new[] { IPAddress.Loopback });
        });

        using Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "echo.example.com", echo.Port);
        Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
        await AssertEchoAsync(s);
        Assert.Equal("echo.example.com", asked);
    }

    [Fact]
    public async Task HttpConnect_TunnelsOpaqueBytes_IncludingBytesSentWithTheHeader()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);

        using Socket s = await ConnectAsync(proxy.ListenEndPoint);
        // Early data after the head (e.g. a TLS ClientHello) must be forwarded, not dropped.
        await s.SendAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{echo.Port} HTTP/1.1\r\nHost: x\r\n\r\nEARLY"), SocketFlags.None);
        string head = await ReadHttpHeadAsync(s);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Equal("EARLY", Encoding.ASCII.GetString(await ReadExactlyAsync(s, 5)));
        await AssertEchoAsync(s);
    }

    [Fact]
    public async Task HttpForward_RewritesToOriginForm_AndForcesConnectionClose()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        Task<string> captured = Task.Run(async () =>
        {
            using Socket c = await origin.AcceptSocketAsync();
            string req = await ReadHttpHeadAsync(c);
            await c.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"), SocketFlags.None);
            c.Shutdown(SocketShutdown.Send);
            return req;
        });

        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);

        using Socket s = await ConnectAsync(proxy.ListenEndPoint);
        await s.SendAsync(Encoding.ASCII.GetBytes(
            $"GET http://127.0.0.1:{originPort}/a/b?c=1 HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\n" +
            "Proxy-Connection: keep-alive\r\nProxy-Authorization: Basic secret\r\nAccept: */*\r\n\r\n"), SocketFlags.None);

        string response = await ReadHttpHeadAsync(s);
        Assert.StartsWith("HTTP/1.1 200 OK", response);

        string req = await captured.WaitAsync(Timeout);
        Assert.StartsWith("GET /a/b?c=1 HTTP/1.1\r\n", req);
        Assert.Contains("Connection: close\r\n", req);
        Assert.Contains("Accept: */*\r\n", req);
        Assert.DoesNotContain("Proxy-", req);
        Assert.DoesNotContain("secret", req);
    }

    [Fact]
    public async Task Connect_ToProxyItself_IsRejectedAsLoop()
    {
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => { if (r.Route == "rejected") done.TrySetResult(r); };

        using Socket s = await ConnectAsync(proxy.ListenEndPoint);
        await s.SendAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{proxy.ListenEndPoint.Port} HTTP/1.1\r\n\r\n"), SocketFlags.None);
        Assert.StartsWith("HTTP/1.1 403", await ReadHttpHeadAsync(s));
        Assert.StartsWith("loop:", (await NextRecordAsync(done)).Reason);
        Assert.Equal(1, proxy.Snapshot().Rejected);
    }

    [Fact]
    public async Task BuiltInExclusions_SendLoopbackDestinationDirect_NotThroughEngine()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings, builtIns: true);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("direct", rec.Route);
        Assert.Null(rec.Nic);
        Assert.Equal(0, engine.Snapshot().TotalConnections);
        LocalProxyStatistics statistics = proxy.Snapshot();
        Assert.Equal(4096, statistics.DirectBytesUp);
        Assert.Equal(4096, statistics.DirectBytesDown);
    }

    [Fact]
    public async Task RouteNotViaBoundNic_GoesDirect()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA", index: 7) };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings, route: new FakeRoute(42)); // e.g. VPN ifIndex
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("direct", rec.Route);
        Assert.Equal("route-not-bound-nic:if42", rec.Reason);
    }

    [Fact]
    public async Task AllNicsFailing_FallsBackToDirect_WhenEnabled()
    {
        await using var echo = new LoopbackEchoServer();
        // 192.0.2.1 (TEST-NET-1) is not a local address: bind fails, every pinned attempt fails.
        var bindings = new[] { new NicBinding("gone", IPAddress.Parse("192.0.2.1"), 1) };
        await using var engine = new ConnectionEngine(bindings, new EngineOptions { MaxConnectAttempts = 1 });
        await using var proxy = StartProxy(engine, bindings, fallback: true);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        Assert.Equal("fallback-direct", (await NextRecordAsync(done)).Route);
    }

    [Fact]
    public async Task AllNicsFailing_WithoutFallback_RepliesFailure()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { new NicBinding("gone", IPAddress.Parse("192.0.2.1"), 1) };
        await using var engine = new ConnectionEngine(bindings, new EngineOptions { MaxConnectAttempts = 1 });
        await using var proxy = StartProxy(engine, bindings, fallback: false);

        using Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port);
        Assert.Equal(0x05, (await ReadExactlyAsync(s, 10))[1]);
    }

    [Fact]
    public async Task Socks5_UdpAssociate_IsRefusedWithCommandNotSupported()
    {
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);

        using Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", 53, cmd: 0x03);
        Assert.Equal(0x07, (await ReadExactlyAsync(s, 10))[1]);
    }

    [Fact]
    public async Task Socks5_AuthOnlyClient_IsRefused()
    {
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings);

        using Socket s = await ConnectAsync(proxy.ListenEndPoint);
        await s.SendAsync(new byte[] { 0x05, 0x01, 0x02 }, SocketFlags.None);
        Assert.Equal(new byte[] { 0x05, 0xFF }, await ReadExactlyAsync(s, 2));
    }

    [Fact]
    public async Task ConcurrentConnections_AreDistributedAcrossNics_AndStayPinned()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA"), Nic("nicB") };
        await using var engine = new ConnectionEngine(bindings, new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin });
        await using var proxy = StartProxy(engine, bindings);

        var sockets = new List<Socket>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port);
                Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
                sockets.Add(s);
            }
            foreach (Socket s in sockets) await AssertEchoAsync(s);

            var perNic = proxy.Snapshot().PerNic.ToDictionary(n => n.NicName);
            Assert.Equal(2, perNic["nicA"].Connections);
            Assert.Equal(2, perNic["nicB"].Connections);
            Assert.Equal(2, perNic["nicA"].Active);
            Assert.Equal(2, perNic["nicB"].Active);
        }
        finally
        {
            foreach (Socket s in sockets) s.Dispose();
        }
    }

    [Fact]
    public async Task ExcludedHostSuffix_GoesDirectWithoutAskingEngine()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings, excludedHosts: new[] { "corp.example" },
            resolver: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "intra.corp.example", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("direct", rec.Route);
        Assert.Equal("excluded-host:corp.example", rec.Reason);
    }

    // VELO-30: an IPv6 destination is never NIC-pinned; it is relayed direct (normal Windows
    // routing) and still works end to end. Built-in exclusions are off here so the direct route
    // is attributed to the IPv6 policy gate, not to the ::1 loopback exclusion.
    [Fact]
    public async Task Socks5_IPv6Destination_GoesDirect_AndStillRelaysBytes()
    {
        if (!Socket.OSSupportsIPv6) return; // environment without IPv6 loopback

        await using var echo = new LoopbackEchoServer(IPAddress.IPv6Loopback);
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        await using var proxy = StartProxy(engine, bindings, builtIns: false);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "::1", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("direct", rec.Route);
        Assert.Null(rec.Nic);
        Assert.Equal("ipv6-not-accelerated", rec.Reason);
        Assert.Equal(0, engine.Snapshot().TotalConnections); // never asked the engine
    }

    // VELO-30 (NIC IP change / reconnect): when one bound NIC's local address is no longer
    // assignable (its IP changed, or it was unplugged and the old binding is stale), the engine's
    // cross-NIC connect retry opens the new connection on a healthy NIC instead of breaking it.
    // The connection is accelerated via the surviving NIC, not dropped.
    [Fact]
    public async Task StaleNicBinding_NewConnectionFailsOverToHealthyNic_NotBroken()
    {
        await using var echo = new LoopbackEchoServer();
        var bindings = new[]
        {
            new NicBinding("stale", IPAddress.Parse("192.0.2.1"), 1), // TEST-NET-1: bind fails (IP gone)
            new NicBinding("healthy", IPAddress.Loopback, 2),
        };
        // Attempts >= NIC count so a first attempt landing on the stale NIC still retries the other.
        await using var engine = new ConnectionEngine(bindings, new EngineOptions { MaxConnectAttempts = 2 });
        await using var proxy = StartProxy(engine, bindings, builtIns: false);
        var done = new TaskCompletionSource<ProxyConnectionRecord>();
        proxy.ConnectionCompleted += r => done.TrySetResult(r);

        using (Socket s = await Socks5ConnectAsync(proxy.ListenEndPoint, "127.0.0.1", echo.Port))
        {
            Assert.Equal(0x00, (await ReadExactlyAsync(s, 10))[1]);
            await AssertEchoAsync(s);
        }

        ProxyConnectionRecord rec = await NextRecordAsync(done);
        Assert.Equal("accelerated", rec.Route);
        Assert.Equal("healthy", rec.Nic); // never the stale binding
    }

    // VELO-30 (stop recovery): disposing the proxy releases the listen port and leaves no residual
    // listener. Clients that were pointed at it simply get connection-refused; nothing else changed.
    [Fact]
    public async Task Dispose_ReleasesListenPort_SoClientsSimplyLoseTheProxy()
    {
        var bindings = new[] { Nic("nicA") };
        await using var engine = new ConnectionEngine(bindings);
        var proxy = StartProxy(engine, bindings);
        IPEndPoint endpoint = proxy.ListenEndPoint;

        // Sanity: the port accepts while running.
        using (Socket live = await ConnectAsync(endpoint)) { }

        await proxy.DisposeAsync();

        using var s = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var cts = new CancellationTokenSource(Timeout);
            await s.ConnectAsync(endpoint, cts.Token);
        });
    }

    [Fact]
    public void Options_RejectNonLoopbackListen()
    {
        Assert.Throws<ArgumentException>(() => LocalProxyOptions.Create(new IPEndPoint(IPAddress.Any, 18080)));
    }
}

public class DestinationPolicyTests
{
    private static DestinationPolicy Policy(IRouteInspector? route = null, params string[] excluded) => new(new DestinationPolicyOptions
    {
        Bindings = new[]
        {
            new NicBinding("A", IPAddress.Parse("192.168.0.18"), 11),
            new NicBinding("B", IPAddress.Parse("192.168.0.107"), 12),
        },
        ProxyListenEndPoint = new IPEndPoint(IPAddress.Loopback, 18080),
        ExcludedNetworks = excluded.Select(IPNetwork.Parse).ToList(),
        RouteInspector = route,
    });

    private sealed class FixedRoute : IRouteInspector
    {
        private readonly int? _i;
        public FixedRoute(int? i) => _i = i;
        public int? GetBestInterfaceIndex(IPAddress destination) => _i;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.20.0.1")]
    [InlineData("192.168.0.1")]
    [InlineData("100.118.68.33")]   // Tailscale (CGNAT)
    [InlineData("169.254.1.1")]
    [InlineData("224.0.0.251")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd7a:115c:a1e0::1")] // Tailscale IPv6
    [InlineData("ff02::1")]
    [InlineData("::ffff:192.168.0.1")]
    public void BuiltInExclusions_GoDirect(string address)
    {
        ProxyRouteResult r = Policy().Evaluate(new IPEndPoint(IPAddress.Parse(address), 443));
        Assert.Equal(ProxyRouteDecision.Direct, r.Decision);
    }

    [Fact]
    public void PublicIPv4_IsAccelerated()
    {
        Assert.Equal(ProxyRouteDecision.Accelerate, Policy().Evaluate(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 443)).Decision);
    }

    [Fact]
    public void PrivateIPv4_CanBeAcceleratedOnlyForExplicitTesting()
    {
        var policy = new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = new[]
            {
                new NicBinding("A", IPAddress.Parse("192.168.0.18"), 11),
                new NicBinding("B", IPAddress.Parse("192.168.0.107"), 12),
            },
            ProxyListenEndPoint = new IPEndPoint(IPAddress.Loopback, 18080),
            RouteInspector = new FixedRoute(11),
            AllowPrivateNetworksForTesting = true,
        });

        Assert.Equal(ProxyRouteDecision.Accelerate,
            policy.Evaluate(new IPEndPoint(IPAddress.Parse("192.168.0.53"), 8080)).Decision);
    }

    [Fact]
    public void PublicIPv6_GoesDirect_WithExplicitReason()
    {
        ProxyRouteResult r = Policy().Evaluate(new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 443));
        Assert.Equal(ProxyRouteDecision.Direct, r.Decision);
        Assert.Equal("ipv6-not-accelerated", r.Reason);
    }

    // VELO-30: the IPv6 fail-safe must not depend on the binding set only being IPv4. Even when an
    // IPv6 binding exists and Windows' best route points at it, an IPv6 destination still goes direct
    // while AccelerateIPv6 is off — IPv6 is never NIC-pinned in this phase (ADR 0010).
    [Fact]
    public void PublicIPv6_WithIPv6Binding_StillGoesDirect_WhenIPv6AccelerationDisabled()
    {
        var policy = new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = new[]
            {
                new NicBinding("A", IPAddress.Parse("192.168.0.18"), 11),
                new NicBinding("A6", IPAddress.Parse("2001:db8::18"), 11),
            },
            ProxyListenEndPoint = new IPEndPoint(IPAddress.Loopback, 18080),
            RouteInspector = new FixedRoute(11), // route IS via the bound NIC
            AccelerateIPv6 = false,
        });

        ProxyRouteResult r = policy.Evaluate(new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 443));
        Assert.Equal(ProxyRouteDecision.Direct, r.Decision);
        Assert.Equal("ipv6-not-accelerated", r.Reason);
    }

    // The gate is an explicit policy decision, not a hard block: with IPv6 acceleration enabled but no
    // IPv6 binding, the decision reverts to the binding-family fallback (still direct, different reason).
    [Fact]
    public void PublicIPv6_WithAccelerationEnabledButNoBinding_FallsBackToNoBinding()
    {
        var policy = new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = new[] { new NicBinding("A", IPAddress.Parse("192.168.0.18"), 11) },
            ProxyListenEndPoint = new IPEndPoint(IPAddress.Loopback, 18080),
            AccelerateIPv6 = true,
        });

        ProxyRouteResult r = policy.Evaluate(new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 443));
        Assert.Equal(ProxyRouteDecision.Direct, r.Decision);
        Assert.Equal("no-binding-for-ipv6", r.Reason);
    }

    [Fact]
    public void UserExcludedNetwork_GoesDirect()
    {
        Assert.Equal(ProxyRouteDecision.Direct,
            Policy(null, "203.0.113.0/24").Evaluate(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 443)).Decision);
    }

    [Theory]
    [InlineData(11, ProxyRouteDecision.Accelerate)]
    [InlineData(12, ProxyRouteDecision.Accelerate)]
    [InlineData(99, ProxyRouteDecision.Direct)]   // VPN / Tailscale exit node owns the route
    [InlineData(null, ProxyRouteDecision.Direct)] // undeterminable -> fail safe
    public void RouteCheck_AcceleratesOnlyViaBoundNics(int? ifIndex, ProxyRouteDecision expected)
    {
        Assert.Equal(expected, Policy(new FixedRoute(ifIndex)).Evaluate(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 443)).Decision);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.0.18")]
    [InlineData("0.0.0.0")]
    public void ProxyOwnPort_IsRejectedAsLoop(string address)
    {
        Assert.Equal(ProxyRouteDecision.Reject, Policy().Evaluate(new IPEndPoint(IPAddress.Parse(address), 18080)).Decision);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("nas")]
    [InlineData("printer.local")]
    [InlineData("router.home.arpa")]
    [InlineData("mybox.tail1234.ts.net")]
    public void LocalHostNames_GoDirect(string host)
    {
        Assert.Equal(ProxyRouteDecision.Direct, Policy().EvaluateHost(host)?.Decision);
    }

    [Theory]
    [InlineData("www.example.com")]
    [InlineData("8.8.8.8")]
    public void InternetHostNames_AreDecidedPerAddress(string host)
    {
        Assert.Null(Policy().EvaluateHost(host));
    }
}

public class ProxyRequestReaderTests
{
    private static Task<ProxyRequest> Read(byte[] data) => ProxyRequestReader.ReadAsync(new MemoryStream(data), CancellationToken.None);

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public async Task HttpConnect_IPv6Authority()
    {
        ProxyRequest r = await Read(Ascii("CONNECT [2001:db8::1]:443 HTTP/1.1\r\n\r\n"));
        Assert.Equal(ProxyClientProtocol.HttpConnect, r.Protocol);
        Assert.Equal("2001:db8::1", r.Host);
        Assert.Equal(443, r.Port);
    }

    [Theory]
    [InlineData("CONNECT example.com HTTP/1.1\r\n\r\n")]          // no port
    [InlineData("CONNECT example.com:0 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT example.com:70000 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT bad host:443 HTTP/1.1\r\n\r\n")]
    [InlineData("GET /origin-form HTTP/1.1\r\n\r\n")]
    [InlineData("GET https://example.com/ HTTP/1.1\r\n\r\n")]
    [InlineData("GET http://user@example.com/ HTTP/1.1\r\n\r\n")]
    [InlineData("garbage\r\n\r\n")]
    public async Task MalformedOrUnsupportedHttp_IsBadRequest(string request)
    {
        var ex = await Assert.ThrowsAsync<ProxyRequestException>(() => Read(Ascii(request)));
        Assert.Equal(ProxyClientProtocol.HttpConnect, ex.Protocol);
        Assert.Equal(ProxyFailure.BadRequest, ex.Failure);
    }

    [Fact]
    public async Task OversizedHttpHead_IsRejected()
    {
        string big = "CONNECT a.example:443 HTTP/1.1\r\nX: " + new string('a', ProxyRequestReader.MaxHttpHeadBytes) + "\r\n\r\n";
        await Assert.ThrowsAsync<ProxyRequestException>(() => Read(Ascii(big)));
    }

    [Fact]
    public async Task Socks4_IsUnsupported_WithoutProtocol()
    {
        var ex = await Assert.ThrowsAsync<ProxyRequestException>(() => Read(new byte[] { 0x04, 0x01 }));
        Assert.Null(ex.Protocol);
    }

    [Fact]
    public async Task HttpForward_DefaultsPort80_AndAddsHostWhenMissing()
    {
        ProxyRequest r = await Read(Ascii("GET http://example.com HTTP/1.0\r\nAccept: */*\r\n\r\n"));
        Assert.Equal(ProxyClientProtocol.HttpForward, r.Protocol);
        Assert.Equal(80, r.Port);
        string head = Encoding.ASCII.GetString(r.InitialUpstreamData);
        Assert.StartsWith("GET / HTTP/1.0\r\n", head);
        Assert.Contains("Host: example.com\r\n", head);
    }
}
