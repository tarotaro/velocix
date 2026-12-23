using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using Xunit;

namespace MultiLAN.Core.Tests;

public class AdapterFilterTests
{
    private static readonly AdapterFilterOptions Default = new();

    [Fact]
    public void PhysicalEthernetUp_IsCandidate()
    {
        var info = AdapterFilter.Classify(TestData.Adapter("Ethernet", "Killer E3100G 2.5 Gigabit Ethernet"), Default);
        Assert.True(info.IsCandidate);
        Assert.False(info.IsVirtual);
        Assert.Equal(string.Empty, info.ExclusionReason);
    }

    [Theory]
    [InlineData("Tailscale", "Tailscale Tunnel")]
    [InlineData("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter")]
    [InlineData("VirtualBox Host-Only", "VirtualBox Host-Only Ethernet Adapter")]
    [InlineData("wg0", "WireGuard Tunnel")]
    [InlineData("TAP", "TAP-Windows Adapter V9")]
    [InlineData("Docker", "Docker Bridge")]
    public void VirtualAndVpnAdapters_AreExcluded(string name, string desc)
    {
        var info = AdapterFilter.Classify(TestData.Adapter(name, desc), Default);
        Assert.False(info.IsCandidate);
        Assert.True(info.IsVirtual);
        Assert.Equal("virtual/VPN adapter", info.ExclusionReason);
    }

    [Fact]
    public void UsbEthernet_NotMisclassifiedAsVirtual()
    {
        // USB 2.5GbE must remain a candidate (spec warns against over-filtering USB NICs).
        var info = AdapterFilter.Classify(
            TestData.Adapter("Ethernet 2", "USB 2.5G LAN Adapter", ipv4: "192.168.1.11"), Default);
        Assert.True(info.IsCandidate);
    }

    [Fact]
    public void Wireless_ExcludedByDefault_IncludedWhenOptedIn()
    {
        var wifi = TestData.Adapter("Wi-Fi", "Killer Wi-Fi 6E AX1675x", type: NetworkInterfaceType.Wireless80211);
        AdapterInfo defaultInfo = AdapterFilter.Classify(wifi, Default);
        Assert.False(defaultInfo.IsCandidate);
        Assert.True(defaultInfo.IsExplicitlySelectable);
        Assert.True(AdapterFilter.Classify(wifi, new AdapterFilterOptions { IncludeWireless = true }).IsCandidate);
    }

    [Fact]
    public void DownAdapter_ExcludedUnlessIncludeDown()
    {
        var down = TestData.Adapter("Ethernet 3", "Realtek Gaming 2.5GbE", status: OperationalStatus.Down);
        Assert.False(AdapterFilter.Classify(down, Default).IsCandidate);
        Assert.True(AdapterFilter.Classify(down, new AdapterFilterOptions { IncludeDown = true, RequireUnicastAddress = false }).IsCandidate);
    }

    [Fact]
    public void Loopback_IsExcluded()
    {
        var lo = TestData.Adapter("loopback", "Software Loopback Interface 1", type: NetworkInterfaceType.Loopback, ipv4: "127.0.0.1");
        Assert.False(AdapterFilter.Classify(lo, Default).IsCandidate);
    }

    [Fact]
    public void NoRoutableAddress_IsExcluded()
    {
        var linkLocal = TestData.Adapter("Ethernet 4", "Realtek 2.5GbE", ipv4: "169.254.5.5");
        Assert.False(AdapterFilter.Classify(linkLocal, Default).IsCandidate);
        Assert.Equal("no routable unicast address", AdapterFilter.Classify(linkLocal, Default).ExclusionReason);
    }

    [Fact]
    public void MixedSet_YieldsOnlyPhysicalCandidates()
    {
        var descriptors = new[]
        {
            TestData.Adapter("Ethernet", "Killer E3100G 2.5 Gigabit Ethernet", ipv4: "192.168.1.10"),
            TestData.Adapter("Ethernet 2", "USB 2.5G LAN Adapter", ipv4: "192.168.1.11"),
            TestData.Adapter("Tailscale", "Tailscale Tunnel", type: NetworkInterfaceType.Tunnel, ipv4: "100.64.0.1"),
            TestData.Adapter("Wi-Fi", "Killer Wi-Fi 6E", type: NetworkInterfaceType.Wireless80211, ipv4: "192.168.1.20"),
        };
        var candidates = AdapterFilter.Classify(descriptors, Default).Where(a => a.IsCandidate).ToList();
        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, c => Assert.StartsWith("Ethernet", c.Name));
    }
}
