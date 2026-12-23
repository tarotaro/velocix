using System.Net.NetworkInformation;
using MultiLAN.Core.Health;
using MultiLAN.Service.Nics;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Unit tests for the service's NIC health bridge (VELO-15): every inventory refresh is
/// mapped to observations and applied to the Core state machine — candidate tracking,
/// removal/link-down stops, cooldown-gated rejoin and address-change revalidation — with
/// a manual clock, so no real NIC events or wall-clock waits are involved.
/// </summary>
public class NicHealthMonitorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static (NicHealthMonitor monitor, ManualTimeProvider time) NewMonitor(NicHealthOptions? options = null)
    {
        var time = new ManualTimeProvider(T0);
        return (new NicHealthMonitor(options, time), time);
    }

    private static NicHealthRecord Record(NicHealthMonitor monitor, string name)
    {
        NicHealthRecord record = Assert.Single(monitor.Snapshot(), r => r.NicName == name);
        return record;
    }

    [Fact]
    public void Observe_TracksCandidatesAsAvailable_IgnoresVirtualAdapters()
    {
        (NicHealthMonitor monitor, _) = NewMonitor();
        var source = new MutableAdapterSource();

        monitor.Observe(new NicInventoryMonitor(source).Refresh());

        Assert.Equal(NicHealthState.Available, Record(monitor, "ether-a").State);
        Assert.Equal(NicHealthState.Available, Record(monitor, "ether-b").State);
        // The Tailscale tunnel adapter is excluded by Core's filter and never a candidate:
        // it must not accumulate a health record (and thus reports no health over IPC).
        Assert.Equal(2, monitor.Snapshot().Count);
        Assert.False(monitor.TryGetHealth("Tailscale", out _));
    }

    [Fact]
    public void Wireless_ConnectFailuresWhileLinkIsUp_ExcludeItFromNewConnections_ThenRejoin()
    {
        (NicHealthMonitor monitor, ManualTimeProvider time) = NewMonitor();
        var source = new MutableAdapterSource();
        source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        var inventory = new NicInventoryMonitor(source);
        monitor.Observe(inventory.Refresh());
        Assert.Equal(NicHealthState.Available, Record(monitor, "Wi-Fi").State);

        // Weak signal: the OS still reports the link up, only connects fail (VELO-89).
        for (int i = 0; i < new NicHealthOptions().StoppedFailureThreshold; i++)
            monitor.Tracker.RecordConnectFailure("Wi-Fi");
        monitor.Observe(inventory.Refresh());
        Assert.False(monitor.Tracker.IsSelectable("Wi-Fi"));
        Assert.True(monitor.Tracker.IsSelectable("ether-a"));

        time.Advance(TimeSpan.FromSeconds(31));
        Assert.True(monitor.Tracker.IsSelectable("Wi-Fi")); // probe-eligible again
        monitor.Tracker.RecordConnectSuccess("Wi-Fi");
        Assert.Equal(NicHealthState.Available, Record(monitor, "Wi-Fi").State);
    }

    [Fact]
    public void Wireless_LinkDown_StopsWithTheLinkReason_NotTheDefaultPolicyReason()
    {
        (NicHealthMonitor monitor, _) = NewMonitor();
        var source = new MutableAdapterSource();
        source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        var inventory = new NicInventoryMonitor(source);
        monitor.Observe(inventory.Refresh());

        source.SetOperationalStatus("Wi-Fi", OperationalStatus.Down);
        monitor.Observe(inventory.Refresh());

        Assert.Equal(NicHealthState.Stopped, Record(monitor, "Wi-Fi").State);
        Assert.Contains("not up", Record(monitor, "Wi-Fi").Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("excluded by default", Record(monitor, "Wi-Fi").Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovedNic_MarksStopped_OtherNicStaysAvailable()
    {
        (NicHealthMonitor monitor, _) = NewMonitor();
        var source = new MutableAdapterSource();
        var inventory = new NicInventoryMonitor(source);
        monitor.Observe(inventory.Refresh());

        source.Remove("ether-b");
        monitor.Observe(inventory.Refresh());

        Assert.Equal(NicHealthState.Stopped, Record(monitor, "ether-b").State);
        Assert.Contains("removed", Record(monitor, "ether-b").Reason, StringComparison.Ordinal);
        Assert.Equal(NicHealthState.Available, Record(monitor, "ether-a").State);
    }

    [Fact]
    public void LinkDown_MarksStopped_LinkUpWaitsForCooldown_ThenRevalidates()
    {
        (NicHealthMonitor monitor, ManualTimeProvider time) = NewMonitor(); // default 30s cooldown
        var source = new MutableAdapterSource();
        var inventory = new NicInventoryMonitor(source);
        monitor.Observe(inventory.Refresh());

        // Cable pulled: the OS reports the adapter down and Core's filter drops it from
        // the candidate set — the health tracker must stop it (not silently keep selecting).
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        NicInventoryMonitor.RefreshResult down = inventory.Refresh();
        monitor.Observe(down);

        Assert.DoesNotContain(down.Candidates, c => c.Name == "ether-b");
        Assert.Equal(NicHealthState.Stopped, Record(monitor, "ether-b").State);
        Assert.Contains("not a candidate", Record(monitor, "ether-b").Reason, StringComparison.Ordinal);

        // Cable re-seated before the cooldown elapsed: flap damping keeps it out.
        source.SetOperationalStatus("ether-b", OperationalStatus.Up);
        monitor.Observe(inventory.Refresh());
        Assert.Equal(NicHealthState.Stopped, Record(monitor, "ether-b").State);

        // Cooldown elapsed: rejoin candidate — the next successful connection probes it back in.
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, Record(monitor, "ether-b").State);
        monitor.Tracker.RecordConnectSuccess("ether-b");
        Assert.Equal(NicHealthState.Available, Record(monitor, "ether-b").State);
    }

    [Fact]
    public void AddressChange_MarksRevalidating()
    {
        (NicHealthMonitor monitor, _) = NewMonitor();
        var source = new MutableAdapterSource();
        var inventory = new NicInventoryMonitor(source);
        monitor.Observe(inventory.Refresh());

        // DHCP moved ether-b to a new address: the engine binding changed, so the NIC
        // must revalidate through a connection attempt instead of being trusted blindly.
        source.SetAddress("ether-b", "192.168.77.10");
        monitor.Observe(inventory.Refresh());

        Assert.Equal(NicHealthState.Revalidating, Record(monitor, "ether-b").State);
        Assert.Contains("address/interface changed", Record(monitor, "ether-b").Reason, StringComparison.Ordinal);
        Assert.Equal(NicHealthState.Available, Record(monitor, "ether-a").State);
    }

    [Fact]
    public void RepeatedIdenticalRefreshes_AreIdempotent()
    {
        (NicHealthMonitor monitor, ManualTimeProvider time) = NewMonitor();
        var source = new MutableAdapterSource();
        var inventory = new NicInventoryMonitor(source);

        monitor.Observe(inventory.Refresh());
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        monitor.Observe(inventory.Refresh());
        source.SetOperationalStatus("ether-b", OperationalStatus.Up);
        monitor.Observe(inventory.Refresh());

        // The cooldown started at the down observation; repeated up-refreshes must not
        // push it back (a periodic timer refreshes far more often than the cooldown).
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(NicHealthState.Stopped, Record(monitor, "ether-b").State);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(NicHealthState.Revalidating, Record(monitor, "ether-b").State);
    }
}
