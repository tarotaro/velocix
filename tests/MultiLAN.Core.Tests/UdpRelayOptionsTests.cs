using System.Net;
using MultiLAN.Core.Net.Relay;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Validation contract for <see cref="UdpRelayOptions"/> (VELO-52): loopback-by-default
/// listen, explicit non-loopback opt-in, port/size/idle ranges and the cross-family
/// independence of the listen and upstream endpoints.
/// </summary>
public class UdpRelayOptionsTests
{
    private static IPEndPoint Loopback(int port) => new(IPAddress.Loopback, port);

    [Fact]
    public void Create_Defaults_AreLoopbackAndSane()
    {
        var o = UdpRelayOptions.Create(Loopback(0), Loopback(9000));

        Assert.Equal(UdpRelayOptions.DefaultMaxConcurrentFlows, o.MaxConcurrentFlows);
        Assert.Equal(UdpRelayOptions.DefaultDatagramSize, o.DatagramSize);
        Assert.Equal(UdpRelayOptions.DefaultIdleTimeout, o.IdleTimeout);
        Assert.False(o.AllowNonLoopbackListen);
    }

    [Fact]
    public void Create_RejectsNonLoopbackListen_WithoutOptIn()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => UdpRelayOptions.Create(new IPEndPoint(IPAddress.Parse("10.0.0.5"), 5000), Loopback(9000)));
        Assert.Equal("listenEndPoint", ex.ParamName);
    }

    [Fact]
    public void Create_AllowsNonLoopbackListen_WithOptIn()
    {
        var o = UdpRelayOptions.Create(
            new IPEndPoint(IPAddress.Parse("10.0.0.5"), 5000), Loopback(9000), allowNonLoopbackListen: true);
        Assert.True(o.AllowNonLoopbackListen);
    }

    [Fact]
    public void Create_RejectsUpstreamPortZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UdpRelayOptions.Create(Loopback(0), Loopback(0)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(UdpRelayOptions.MaxConcurrentFlowsCeiling + 1)]
    public void Create_RejectsOutOfRangeMaxFlows(int flows)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => UdpRelayOptions.Create(Loopback(0), Loopback(9000), maxConcurrentFlows: flows));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(UdpRelayOptions.MaxDatagramSize + 1)]
    public void Create_RejectsOutOfRangeDatagramSize(int size)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => UdpRelayOptions.Create(Loopback(0), Loopback(9000), datagramSize: size));
    }

    [Fact]
    public void Create_RejectsNonPositiveIdleTimeout()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => UdpRelayOptions.Create(Loopback(0), Loopback(9000), idleTimeout: TimeSpan.Zero));
    }

    [Fact]
    public void Create_AllowsCrossFamilyListenAndUpstream()
    {
        // IPv6 loopback listen, IPv4 upstream — the relay's listen and flow families are
        // independent, so this must be accepted.
        var o = UdpRelayOptions.Create(
            new IPEndPoint(IPAddress.IPv6Loopback, 0), new IPEndPoint(IPAddress.Loopback, 9000));
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetworkV6, o.ListenEndPoint.AddressFamily);
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, o.UpstreamEndPoint.AddressFamily);
    }
}
