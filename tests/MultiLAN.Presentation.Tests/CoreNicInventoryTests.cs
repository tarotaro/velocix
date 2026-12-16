using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Presentation.Nics;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// Verifies the GUI's NIC inventory is a thin projection over Core's classification: it must
/// reuse <see cref="AdapterFilter"/>/<see cref="AdapterDiscovery"/> and not re-decide what a
/// candidate is.
/// </summary>
public sealed class CoreNicInventoryTests
{
    private sealed class FakeSource(IReadOnlyList<AdapterDescriptor> adapters) : INetworkAdapterSource
    {
        public IReadOnlyList<AdapterDescriptor> GetAdapters() => adapters;
    }

    private static AdapterDescriptor Physical(string name, long speed) => new()
    {
        Id = name,
        Name = name,
        Description = name + " Controller",
        InterfaceType = NetworkInterfaceType.Ethernet,
        OperationalStatus = OperationalStatus.Up,
        IPv4InterfaceIndex = 10,
        SpeedBitsPerSecond = speed,
        UnicastAddresses = new[] { new IpAddressInfo(IPAddress.Parse("192.168.1.5"), 24) },
    };

    private static AdapterDescriptor Tailscale() => new()
    {
        Id = "ts",
        Name = "Tailscale",
        Description = "Tailscale Tunnel",
        InterfaceType = NetworkInterfaceType.Ethernet,
        OperationalStatus = OperationalStatus.Up,
        SpeedBitsPerSecond = -1,
        UnicastAddresses = new[] { new IpAddressInfo(IPAddress.Parse("100.64.0.1"), 32) },
    };

    private static CoreNicInventory Build(params AdapterDescriptor[] adapters)
        => new(new AdapterDiscovery(new FakeSource(adapters)));

    [Fact]
    public void Candidates_ReusesCoreFilter_ExcludesVirtual()
    {
        CoreNicInventory inv = Build(Physical("Ethernet", 2_500_000_000), Tailscale());

        IReadOnlyList<NicDisplay> candidates = inv.GetCandidates();

        Assert.Single(candidates);
        Assert.Equal("Ethernet", candidates[0].Name);
        Assert.Equal(2_500_000_000, candidates[0].ReportedLinkSpeedBitsPerSecond);
        Assert.Equal("192.168.1.5", candidates[0].Address);
    }

    [Fact]
    public void GetAll_IncludesExcluded_WithReason()
    {
        CoreNicInventory inv = Build(Physical("Ethernet", 2_500_000_000), Tailscale());

        NicDisplay ts = Assert.Single(inv.GetAll(), n => n.Name == "Tailscale");

        Assert.False(ts.IsCandidate);
        Assert.True(ts.IsVirtual);
        Assert.False(string.IsNullOrEmpty(ts.ExclusionReason));
    }

    [Fact]
    public void TwoPhysicalNics_BothCandidates()
    {
        CoreNicInventory inv = Build(
            Physical("Ethernet", 2_500_000_000),
            Physical("Ethernet 2", 2_500_000_000));

        Assert.Equal(2, inv.GetCandidates().Count);
    }
}
