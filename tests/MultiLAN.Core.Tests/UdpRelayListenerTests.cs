using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Datagram;
using MultiLAN.Core.Net.Relay;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Real-socket loopback tests for the user-mode UDP relay (VELO-52): datagram roundtrip
/// through a NIC-pinned upstream flow (IPv4 and IPv6), per-NIC flow distribution, the
/// concurrency cap, idle-flow sweep, the NIC-bind fail-safe and clean shutdown.
///
/// Egress-NIC pinning via IP_UNICAST_IF is not observable on loopback (ifIndex 0 → not
/// applied); its real effect is deferred to the Windows multi-NIC acceptance gate (ADR 0009
/// U1). These tests cover the relay's data path and lifecycle contract only.
/// </summary>
public class UdpRelayListenerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static IReadOnlyList<NicBinding> Nics(IPAddress addr, params string[] names) =>
        names.Select(n => new NicBinding(n, addr, 0)).ToList();

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task SingleFlow_RoundtripsThroughRelay_AndCountsBytes(string loopback)
    {
        var addr = IPAddress.Parse(loopback);
        await using var echo = new UdpEcho(addr);

        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), echo.EndPoint);
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.RoundRobin);
        await using var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();

        using var client = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        client.Connect(relay.ListenEndPoint);

        var payload = new byte[] { 10, 20, 30, 40, 50 };
        await client.SendAsync(payload, SocketFlags.None);

        var buf = new byte[256];
        using var cts = new CancellationTokenSource(Timeout);
        int received = await client.ReceiveAsync(buf, SocketFlags.None, cts.Token);

        Assert.Equal(payload, buf[..received]);

        Assert.True(await WaitUntilAsync(() => relay.Snapshot().DatagramsUpstreamToClient >= 1, Timeout));
        UdpRelayStatistics stats = relay.Snapshot();
        Assert.Equal(1, stats.FlowsOpened);
        Assert.Equal(1, stats.DatagramsClientToUpstream);
        Assert.Equal(1, stats.DatagramsUpstreamToClient);
        Assert.Equal(payload.Length, stats.BytesClientToUpstream);
        Assert.Equal(payload.Length, stats.BytesUpstreamToClient);
        Assert.Single(stats.PerNic);
        Assert.Equal("nic-a", stats.PerNic[0].NicName);
        Assert.Equal(1, stats.PerNic[0].Flows);
    }

    [Fact]
    public async Task MultipleClients_DistributeFlowsAcrossNics_RoundRobin()
    {
        var addr = IPAddress.Loopback;
        await using var echo = new UdpEcho(addr);

        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), echo.EndPoint);
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a", "nic-b"), LoadBalancingStrategy.RoundRobin);
        await using var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();

        var clients = new List<Socket>();
        for (int i = 0; i < 4; i++)
        {
            var c = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            c.Connect(relay.ListenEndPoint);
            await c.SendAsync(new byte[] { (byte)i }, SocketFlags.None);
            clients.Add(c);
        }

        try
        {
            Assert.True(await WaitUntilAsync(() => relay.Snapshot().FlowsOpened >= 4, Timeout));

            UdpRelayStatistics stats = relay.Snapshot();
            Assert.Equal(4, stats.FlowsOpened);
            // Round-robin over two NICs for four distinct client flows → 2 each.
            Assert.Equal(2, stats.PerNic.Count);
            Assert.All(stats.PerNic, n => Assert.Equal(2, n.Flows));
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact]
    public async Task NewClientBeyondMaxFlows_IsRejected_NotCrashed()
    {
        var addr = IPAddress.Loopback;
        await using var echo = new UdpEcho(addr);

        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), echo.EndPoint, maxConcurrentFlows: 1);
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.RoundRobin);
        await using var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();

        using var first = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        first.Connect(relay.ListenEndPoint);
        await first.SendAsync(new byte[] { 1 }, SocketFlags.None);
        Assert.True(await WaitUntilAsync(() => relay.Snapshot().ActiveFlows == 1, Timeout));

        using var second = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        second.Connect(relay.ListenEndPoint);
        await second.SendAsync(new byte[] { 2 }, SocketFlags.None);

        Assert.True(await WaitUntilAsync(() => relay.Snapshot().FlowsRejected >= 1, Timeout));
        UdpRelayStatistics stats = relay.Snapshot();
        Assert.Equal(1, stats.ActiveFlows);
        Assert.Equal(1, stats.FlowsOpened);
    }

    [Fact]
    public async Task IdleFlow_IsSweptAndReleasesNicSlot()
    {
        var addr = IPAddress.Loopback;
        await using var echo = new UdpEcho(addr);

        var options = UdpRelayOptions.Create(
            new IPEndPoint(addr, 0), echo.EndPoint, idleTimeout: TimeSpan.FromMilliseconds(300));
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.LeastConnections);
        await using var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();

        using var client = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        client.Connect(relay.ListenEndPoint);
        await client.SendAsync(new byte[] { 7 }, SocketFlags.None);

        Assert.True(await WaitUntilAsync(() => relay.Snapshot().ActiveFlows == 1, Timeout));
        // After the idle window with no further traffic, the sweeper tears the flow down.
        Assert.True(await WaitUntilAsync(() => relay.Snapshot().ActiveFlows == 0, Timeout));
    }

    [Fact]
    public async Task UpstreamBindFailure_IsFailSafe_CountsAndKeepsLoopAlive()
    {
        var addr = IPAddress.Loopback;
        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), new IPEndPoint(addr, 9000));
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.RoundRobin);
        await using var relay = new UdpRelayListener(options, selector, new ThrowingBinder());
        relay.Start();

        using var client = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        client.Connect(relay.ListenEndPoint);
        await client.SendAsync(new byte[] { 1 }, SocketFlags.None);

        Assert.True(await WaitUntilAsync(() => relay.Snapshot().UpstreamBindFailures >= 1, Timeout));
        Assert.Equal(0, relay.Snapshot().ActiveFlows);

        // The receive loop survives a bind failure: a second datagram is still processed.
        await client.SendAsync(new byte[] { 2 }, SocketFlags.None);
        Assert.True(await WaitUntilAsync(() => relay.Snapshot().UpstreamBindFailures >= 2, Timeout));
    }

    [Fact]
    public async Task Dispose_StopsCleanlyWithActiveFlows()
    {
        var addr = IPAddress.Loopback;
        await using var echo = new UdpEcho(addr);
        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), echo.EndPoint);
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.RoundRobin);
        var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();

        using var client = new Socket(addr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        client.Connect(relay.ListenEndPoint);
        await client.SendAsync(new byte[] { 1 }, SocketFlags.None);
        Assert.True(await WaitUntilAsync(() => relay.Snapshot().ActiveFlows == 1, Timeout));

        // Must not hang or throw even with a live flow mid-relay.
        await relay.DisposeAsync();
        Assert.Equal(0, relay.Snapshot().ActiveFlows);
    }

    [Fact]
    public async Task Start_Twice_Throws()
    {
        var addr = IPAddress.Loopback;
        var options = UdpRelayOptions.Create(new IPEndPoint(addr, 0), new IPEndPoint(addr, 9000));
        var selector = new DatagramFlowNicSelector(Nics(addr, "nic-a"), LoadBalancingStrategy.RoundRobin);
        await using var relay = new UdpRelayListener(options, selector, new NicBoundDatagramBinder());
        relay.Start();
        Assert.Throws<InvalidOperationException>(() => relay.Start());
    }

    /// <summary>A NIC-bound binder that always fails, to exercise the relay's fail-safe path.</summary>
    private sealed class ThrowingBinder : INicBoundDatagramBinder
    {
        public INicBoundDatagramFlow Bind(NicBinding binding, IPEndPoint remote, int id = 0)
            => throw new SocketException((int)SocketError.AddressNotAvailable);
    }

    /// <summary>A loopback UDP echo peer: every datagram received is sent straight back to its sender.</summary>
    private sealed class UdpEcho : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public UdpEcho(IPAddress address)
        {
            _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(address, 0));
            EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }

        public IPEndPoint EndPoint { get; }

        private async Task RunAsync(CancellationToken ct)
        {
            var buf = new byte[65535];
            EndPoint any = new IPEndPoint(
                _socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    SocketReceiveFromResult r = await _socket.ReceiveFromAsync(buf, SocketFlags.None, any, ct).ConfigureAwait(false);
                    await _socket.SendToAsync(buf.AsMemory(0, r.ReceivedBytes), SocketFlags.None, r.RemoteEndPoint, ct).ConfigureAwait(false);
                }
            }
            catch (Exception) { /* cancelled / disposed */ }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try { await _loop.ConfigureAwait(false); } catch { /* ended */ }
            _cts.Dispose();
        }
    }
}
