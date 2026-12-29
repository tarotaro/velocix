using System.Net.NetworkInformation;
using MultiLAN.Service.Nics;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Unit tests for the service's NIC inventory: Core's detection/filtering is reused
/// (not re-implemented) and the change flag drives the engine-session rebuild.
/// </summary>
public class NicInventoryMonitorTests
{
    [Fact]
    public void Refresh_ClassifiesCandidatesAndExcludedAdapters()
    {
        var source = new MutableAdapterSource();
        var monitor = new NicInventoryMonitor(source);

        NicInventoryMonitor.RefreshResult result = monitor.Refresh();

        Assert.Equal(3, result.All.Count);
        Assert.Equal(2, result.Candidates.Count); // ether-a + ether-b
        Assert.All(result.Candidates, c => Assert.True(c.IsCandidate));
        Assert.Contains(result.All, a => a.Name == "Tailscale" && !a.IsCandidate && a.IsVirtual);
        Assert.True(monitor.HasStarted);
        Assert.Equal(2, monitor.CurrentBindings.Count);
    }

    [Fact]
    public void Refresh_DetectsBindingSetChanges()
    {
        var source = new MutableAdapterSource();
        var monitor = new NicInventoryMonitor(source);

        Assert.True(monitor.Refresh().Changed);  // first refresh always counts as changed
        Assert.False(monitor.Refresh().Changed); // identical inventory: no rebuild
        Assert.False(monitor.Refresh().Changed);

        source.Remove("ether-b");
        Assert.True(monitor.Refresh().Changed); // candidate removed: rebuild
        Assert.Single(monitor.CurrentBindings.Bindings);

        source.AddEthernet("ether-c", "Aquantia 5G", "127.0.0.1", 0);
        Assert.True(monitor.Refresh().Changed); // candidate added: rebuild
        Assert.Equal(2, monitor.CurrentBindings.Count);
    }

    [Fact]
    public void Refresh_IgnoresReorderingExcludedSpeedsAndEquivalentUnknownSpeeds()
    {
        var source = new MutableAdapterSource();
        var monitor = new NicInventoryMonitor(source);
        monitor.Refresh();
        source.Remove("ether-a");
        source.AddEthernet("ether-a", "Intel 2.5G Ethernet", "127.0.0.1", 0);
        source.SetSpeed("Tailscale", 100_000_000);
        Assert.False(monitor.Refresh().Changed);

        source.SetSpeed("ether-a", -1);
        Assert.True(monitor.Refresh().Changed);
        source.SetSpeed("ether-a", 0);
        Assert.False(monitor.Refresh().Changed);
        source.SetSpeed("ether-a", 1_000_000_000);
        Assert.True(monitor.Refresh().Changed);
    }

    [Fact]
    public void Bindings_CarryLinkSpeedsPerNic()
    {
        var monitor = new NicInventoryMonitor(new MutableAdapterSource());
        NicInventoryMonitor.RefreshResult result = monitor.Refresh();

        Assert.Equal(2_500_000_000, result.Bindings.LinkSpeeds["ether-a"]);
        Assert.Equal(2_500_000_000, result.Bindings.LinkSpeeds["ether-b"]);
    }

    [Fact]
    public void Wireless_IsDisplayedAsSelectableButExcludedFromAutomaticBindings()
    {
        var source = new MutableAdapterSource();
        source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        var monitor = new NicInventoryMonitor(source);

        NicInventoryMonitor.RefreshResult result = monitor.Refresh();

        Assert.Equal(4, result.All.Count);
        Assert.Equal(2, result.Candidates.Count);
        Assert.Contains(result.All, a => a.Name == "Wi-Fi" && !a.IsCandidate && a.IsExplicitlySelectable);
        Assert.Equal(2, monitor.CurrentBindings.Count); // automatic mode stays wired-only
        Assert.Equal(3, monitor.CurrentSelectableBindings.Count); // explicit mode can opt in

        source.SetOperationalStatus("Wi-Fi", OperationalStatus.Down);
        Assert.True(monitor.Refresh().Changed);
        Assert.Equal(2, monitor.CurrentSelectableBindings.Count); // unavailable Wi-Fi drops from new connections
    }

    [Fact]
    public void Constructor_RejectsNullSource()
    {
        Assert.Throws<ArgumentNullException>(() => new NicInventoryMonitor(null!));
    }
}
