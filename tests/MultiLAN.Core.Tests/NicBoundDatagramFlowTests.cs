using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Datagram;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Real-socket loopback tests for the NIC-pinned UDP flow seam: bind/connect, send/receive
/// roundtrip (IPv4 and IPv6), per-flow statistics, the operation-timeout and cancellation
/// contract (ADR 0003 carried to UDP by ADR 0009 decision 4) and the family-mismatch guard.
///
/// Egress-NIC pinning via IP_UNICAST_IF cannot be verified on loopback (ifIndex 0 → not
/// applied); that is deferred to the real-machine acceptance gate (ADR 0009 U1).
/// </summary>
public class NicBoundDatagramFlowTests
{
    private static NicBinding LoopbackNic(IPAddress address, string name = "loopback") =>
        new(name, address, 0);

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task Bind_And_Roundtrip_RecordsBytesInBothDirections(string loopback)
    {
        var address = IPAddress.Parse(loopback);

        // A bare UDP "peer" socket on loopback echoes one datagram.
        using var peer = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(address, 0));
        var peerEndpoint = (IPEndPoint)peer.LocalEndPoint!;

        var binder = new NicBoundDatagramBinder();
        using INicBoundDatagramFlow flow = binder.Bind(LoopbackNic(address), peerEndpoint, id: 7);

        var payload = new byte[] { 1, 2, 3, 4, 5 };
        int sent = await flow.SendAsync(payload);
        Assert.Equal(payload.Length, sent);

        // Peer receives then echoes back to the flow's source endpoint.
        var recvBuf = new byte[64];
        var from = new IPEndPoint(address, 0) as EndPoint;
        SocketReceiveFromResult got = await peer.ReceiveFromAsync(recvBuf, SocketFlags.None, from);
        Assert.Equal(payload, recvBuf[..got.ReceivedBytes]);
        await peer.SendToAsync(recvBuf.AsMemory(0, got.ReceivedBytes), SocketFlags.None, got.RemoteEndPoint);

        var echoBuf = new byte[64];
        int received = await flow.ReceiveAsync(echoBuf, TimeSpan.FromSeconds(5));
        Assert.Equal(payload, echoBuf[..received]);

        DatagramFlowStatistics stats = flow.Statistics;
        Assert.Equal(7, stats.Id);
        Assert.Equal(1, stats.DatagramsSent);
        Assert.Equal(1, stats.DatagramsReceived);
        Assert.Equal(payload.Length, stats.BytesSent);
        Assert.Equal(payload.Length, stats.BytesReceived);
        Assert.Equal(DatagramFlowStatus.Open, stats.Status);
        Assert.False(stats.UnicastInterfaceApplied); // ifIndex 0 on loopback
    }

    [Fact]
    public async Task ReceiveAsync_OperationTimeout_ThrowsTimeoutAndTerminatesFlow()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var binder = new NicBoundDatagramBinder();
        using INicBoundDatagramFlow flow = binder.Bind(LoopbackNic(IPAddress.Loopback), (IPEndPoint)peer.LocalEndPoint!);

        var buf = new byte[64];
        await Assert.ThrowsAsync<TimeoutException>(
            async () => await flow.ReceiveAsync(buf, TimeSpan.FromMilliseconds(100)));

        Assert.True(flow.IsClosed);
        Assert.Equal(DatagramFlowStatus.Failed, flow.Statistics.Status);
        Assert.NotNull(flow.Statistics.FailureReason);
        Assert.NotNull(flow.Statistics.EndedAtUtc);
    }

    [Fact]
    public async Task ReceiveAsync_CallerCancellation_ThrowsOperationCanceledAndTerminatesFlow()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var binder = new NicBoundDatagramBinder();
        using INicBoundDatagramFlow flow = binder.Bind(LoopbackNic(IPAddress.Loopback), (IPEndPoint)peer.LocalEndPoint!);

        using var cts = new CancellationTokenSource();
        var buf = new byte[64];
        ValueTask<int> pending = flow.ReceiveAsync(buf, timeout: null, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);

        Assert.True(flow.IsClosed);
        Assert.Equal(DatagramFlowStatus.Cancelled, flow.Statistics.Status);
    }

    [Fact]
    public async Task Operations_AfterClose_Throw()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var binder = new NicBoundDatagramBinder();
        INicBoundDatagramFlow flow = binder.Bind(LoopbackNic(IPAddress.Loopback), (IPEndPoint)peer.LocalEndPoint!);

        flow.Close();
        Assert.True(flow.IsClosed);
        Assert.Equal(DatagramFlowStatus.Closed, flow.Statistics.Status);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await flow.SendAsync(new byte[] { 1 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await flow.ReceiveAsync(new byte[8]));
    }

    [Fact]
    public void Bind_FamilyMismatch_Throws()
    {
        var binder = new NicBoundDatagramBinder();
        var ipv4Binding = LoopbackNic(IPAddress.Loopback);
        var ipv6Remote = new IPEndPoint(IPAddress.IPv6Loopback, 9999);

        Assert.Throws<ArgumentException>(() => binder.Bind(ipv4Binding, ipv6Remote));
    }

    [Fact]
    public void Bind_PopulatesStatisticsIdentity()
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)peer.LocalEndPoint!;

        var binder = new NicBoundDatagramBinder();
        using INicBoundDatagramFlow flow = binder.Bind(new NicBinding("nic-a", IPAddress.Loopback, 0), endpoint, id: 3);

        DatagramFlowStatistics stats = flow.Statistics;
        Assert.Equal(3, stats.Id);
        Assert.Equal("nic-a", stats.NicName);
        Assert.Equal(IPAddress.Loopback.ToString(), stats.LocalAddress);
        Assert.Equal(endpoint.ToString(), stats.RemoteEndPoint);
        Assert.Equal(DatagramFlowStatus.Open, stats.Status);
    }
}
