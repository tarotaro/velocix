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
