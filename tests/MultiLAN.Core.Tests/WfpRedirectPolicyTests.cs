using MultiLAN.Core.Wfp;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class WfpRedirectPolicyTests
{
    private static readonly WfpRedirectOptions Options = new()
    {
        RedirectAddress = "127.0.0.1", RedirectPort = 18080,
        TargetProcessPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Apps\Browser.exe" },
    };

    [Fact]
    public void TargetTcpFlowIsRedirectedAndOriginalDestinationIsRetained()
    {
        var result = new WfpRedirectPolicy(Options).Decide(Flow());
        Assert.Equal(WfpRedirectAction.Redirect, result.Action);
        Assert.Equal("203.0.113.8", result.OriginalAddress);
        Assert.Equal(443, result.OriginalPort);
        Assert.Equal(18080, result.RedirectPort);
    }

    [Theory]
    [InlineData(WfpTransportProtocol.Udp, WfpBypassReason.NonTcp)]
    [InlineData(WfpTransportProtocol.Other, WfpBypassReason.NonTcp)]
    public void NonTcpFlowsBypass(WfpTransportProtocol protocol, WfpBypassReason expected)
    {
        var result = new WfpRedirectPolicy(Options).Decide(Flow() with { Protocol = protocol });
        Assert.Equal(WfpRedirectAction.Bypass, result.Action);
        Assert.Equal(expected, result.BypassReason);
    }

    [Fact]
    public void NonTargetProcessBypasses()
    {
        var result = new WfpRedirectPolicy(Options).Decide(Flow() with { ProcessPath = @"C:\Apps\Other.exe" });
        Assert.Equal(WfpBypassReason.NonTargetProcess, result.BypassReason);
    }

    [Theory]
    [InlineData(nameof(WfpFlow.IsDns), WfpBypassReason.Dns)]
    [InlineData(nameof(WfpFlow.IsDhcp), WfpBypassReason.Dhcp)]
    [InlineData(nameof(WfpFlow.IsArp), WfpBypassReason.Arp)]
    [InlineData(nameof(WfpFlow.IsIpv6NeighborDiscovery), WfpBypassReason.Ipv6NeighborDiscovery)]
    [InlineData(nameof(WfpFlow.IsLoopback), WfpBypassReason.Loopback)]
    [InlineData(nameof(WfpFlow.IsProxyProcess), WfpBypassReason.Loopback)]
    [InlineData(nameof(WfpFlow.IsProxyEndpoint), WfpBypassReason.ProxyEndpoint)]
    [InlineData(nameof(WfpFlow.IsLanDestination), WfpBypassReason.LanDestination)]
    [InlineData(nameof(WfpFlow.IsVpnOrTailscale), WfpBypassReason.VpnOrTailscale)]
    public void ExclusionsBypassWithoutChangingDestination(string property, WfpBypassReason expected)
    {
        var flow = Flow();
        flow = property switch
        {
            nameof(WfpFlow.IsDns) => flow with { IsDns = true },
            nameof(WfpFlow.IsDhcp) => flow with { IsDhcp = true },
            nameof(WfpFlow.IsArp) => flow with { IsArp = true },
            nameof(WfpFlow.IsIpv6NeighborDiscovery) => flow with { IsIpv6NeighborDiscovery = true },
            nameof(WfpFlow.IsLoopback) => flow with { IsLoopback = true },
            nameof(WfpFlow.IsProxyProcess) => flow with { IsProxyProcess = true },
            nameof(WfpFlow.IsProxyEndpoint) => flow with { IsProxyEndpoint = true },
            nameof(WfpFlow.IsLanDestination) => flow with { IsLanDestination = true },
            _ => flow with { IsVpnOrTailscale = true },
        };
        var result = new WfpRedirectPolicy(Options).Decide(flow);
        Assert.Equal(WfpRedirectAction.Bypass, result.Action);
        Assert.Equal(expected, result.BypassReason);
        Assert.Equal(443, result.OriginalPort);
    }

    [Fact]
    public void IPv6IsExplicitlyBypassedByDefault() => Assert.Equal(WfpBypassReason.IPv6Disabled,
        new WfpRedirectPolicy(Options).Decide(Flow() with { AddressFamily = WfpAddressFamily.IPv6 }).BypassReason);

    [Fact]
    public void IPv6CanRedirectWhenEnabledAndDestinationMatches()
    {
        var options = Options with { RedirectAddress = "::1", EnableIpv6 = true };
        var result = new WfpRedirectPolicy(options).Decide(Flow() with
        {
            AddressFamily = WfpAddressFamily.IPv6,
            RemoteAddress = "2001:db8::8",
        });

        Assert.Equal(WfpRedirectAction.Redirect, result.Action);
        Assert.Equal("::1", result.RedirectAddress);
    }

    [Theory]
    [InlineData(WfpAddressFamily.IPv4, "::1")]
    [InlineData(WfpAddressFamily.IPv6, "127.0.0.1")]
    public void MismatchedRedirectAddressFamilyFailsOpen(WfpAddressFamily family, string redirectAddress)
    {
        var options = Options with { RedirectAddress = redirectAddress, EnableIpv6 = true };
        var result = new WfpRedirectPolicy(options).Decide(Flow() with { AddressFamily = family });

        Assert.Equal(WfpRedirectAction.Bypass, result.Action);
        Assert.Equal(WfpBypassReason.RedirectAddressFamilyMismatch, result.BypassReason);
        Assert.Equal("203.0.113.8", result.OriginalAddress);
        Assert.Equal(443, result.OriginalPort);
    }

    [Fact]
    public void NullFlowIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new WfpRedirectPolicy(Options).Decide(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-ip-address")]
    public void InvalidRedirectAddressIsRejected(string address)
    {
        Assert.Throws<ArgumentException>(() => new WfpRedirectPolicy(Options with { RedirectAddress = address }));
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(65536)]
    public void RedirectPortMustBeInSupportedRange(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WfpRedirectPolicy(Options with { RedirectPort = port }));
    }

    [Fact]
    public void NullTargetProcessSetIsRejected()
    {
        var options = Options with { TargetProcessPaths = (IReadOnlySet<string>)null! };
        Assert.Throws<ArgumentException>(() => new WfpRedirectPolicy(options));
    }

    [Fact]
    public void ContractDefaultsToFailOpen()
    {
        var response = new WfpRedirectResponse { FlowId = Guid.NewGuid(), Accepted = false };
        Assert.True(response.FailOpen);
        Assert.Equal(1, WfpDriverContract.Version);
    }

    private static WfpFlow Flow() => new()
    {
        AddressFamily = WfpAddressFamily.IPv4, Protocol = WfpTransportProtocol.Tcp,
        LocalAddress = "192.0.2.10", LocalPort = 50000, RemoteAddress = "203.0.113.8", RemotePort = 443,
        ProcessId = 42, ProcessPath = @"C:\Apps\Browser.exe",
    };
}
