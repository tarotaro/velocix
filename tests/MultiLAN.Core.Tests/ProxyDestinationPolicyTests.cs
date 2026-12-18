using System.Net;
using MultiLAN.Core.Net.Proxy.Server;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Unit tests for the forward-proxy destination exclusion policy (VELO-29): by default only
/// public, internet-routable destinations may be dialed, so the proxy never re-originates
/// loopback / LAN / Tailscale / VPN traffic. Each exclusion has an explicit opt-in.
/// </summary>
public class ProxyDestinationPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1")]      // loopback
    [InlineData("::1")]            // loopback v6
    [InlineData("10.0.0.5")]       // RFC 1918
    [InlineData("172.16.3.4")]     // RFC 1918
    [InlineData("192.168.1.10")]   // RFC 1918
    [InlineData("169.254.1.2")]    // link-local
    [InlineData("fe80::1")]        // link-local v6
    [InlineData("100.100.1.1")]    // CGNAT (Tailscale 100.64/10)
    [InlineData("fd00::1234")]     // IPv6 ULA
    [InlineData("224.0.0.1")]      // multicast
    [InlineData("0.0.0.0")]        // unspecified
    [InlineData("::ffff:127.0.0.1")] // IPv4-mapped loopback must be unwrapped and caught
    public void Default_Excludes_NonPublicDestinations(string ip)
    {
        var decision = ProxyDestinationPolicy.Default.Evaluate(IPAddress.Parse(ip));
        Assert.False(decision.Allowed, $"{ip} should be excluded by default");
        Assert.NotNull(decision.Reason);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.216.34")]  // example.com
    [InlineData("2606:4700:4700::1111")] // public IPv6
    [InlineData("100.63.255.255")] // just below the CGNAT block
    [InlineData("100.128.0.1")]    // just above the CGNAT block
    [InlineData("172.15.0.1")]     // just below the 172.16/12 block
    [InlineData("172.32.0.1")]     // just above the 172.16/12 block
    public void Default_Allows_PublicDestinations(string ip)
    {
        Assert.True(ProxyDestinationPolicy.Default.Evaluate(IPAddress.Parse(ip)).Allowed, $"{ip} should be allowed");
    }

    [Fact]
    public void OptIns_PermitExcludedCategories()
    {
        var policy = new ProxyDestinationPolicy(
            allowLoopback: true, allowPrivateNetworks: true, allowLinkLocal: true, allowCarrierGradeNat: true);

        Assert.True(policy.Evaluate(IPAddress.Loopback).Allowed);
        Assert.True(policy.Evaluate(IPAddress.Parse("192.168.1.1")).Allowed);
        Assert.True(policy.Evaluate(IPAddress.Parse("169.254.0.1")).Allowed);
        Assert.True(policy.Evaluate(IPAddress.Parse("100.100.1.1")).Allowed);

        // Multicast / unspecified are refused regardless of the opt-ins.
        Assert.False(policy.Evaluate(IPAddress.Parse("224.0.0.1")).Allowed);
        Assert.False(policy.Evaluate(IPAddress.Any).Allowed);
    }
}
