using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Models;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// The detected wired LAN count against synthetic adapters classified by Core's real filter:
/// it includes wired adapters that are not candidates and nothing that is not a wired LAN.
/// </summary>
public sealed class DetectedWiredLanCountTests
{
    private sealed class FakeSource(params AdapterDescriptor[] adapters) : INetworkAdapterSource
    {
        public IReadOnlyList<AdapterDescriptor> Adapters { get; set; } = adapters;
        public IReadOnlyList<AdapterDescriptor> GetAdapters() => Adapters;
    }

    private static AdapterDescriptor Adapter(
        string name,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet,
        OperationalStatus status = OperationalStatus.Up,
        string? address = "192.168.1.5",
        bool? hardware = null) => new()
    {
        Id = name,
        Name = name,
        Description = name + " Controller",
        InterfaceType = type,
        OperationalStatus = status,
        HardwareInterface = hardware,
        UnicastAddresses = address is null
            ? Array.Empty<IpAddressInfo>()
            : new[] { new IpAddressInfo(IPAddress.Parse(address), 24) },
    };

    private static DashboardViewModel Build(
        FakeSource source, IServiceConnection? service = null, AdapterFilterOptions? options = null)
        => new(new CoreNicInventory(new AdapterDiscovery(source, options)),
            service ?? new UnavailableServiceConnection(), new LocalizationManager());

    [Fact]
    public void MixedInventory_CountsWiredLans_SeparatelyFromCandidates()
    {
        using var vm = Build(new FakeSource(
            Adapter("Ethernet"),
            Adapter("Ethernet 2", status: OperationalStatus.Down, address: null),
            Adapter("Ethernet 3", address: null),
            Adapter("Wi-Fi", NetworkInterfaceType.Wireless80211),
            Adapter("Tailscale", address: "100.64.0.1"),
            Adapter("vEthernet (WSL)"),
            Adapter("Tunnel 1", NetworkInterfaceType.Tunnel),
            Adapter("lo", NetworkInterfaceType.Loopback, address: "127.0.0.1")));

        Assert.Equal(3, vm.DetectedWiredLanCount);
        Assert.Equal(1, vm.CandidateNicCount);
        Assert.Equal(8, vm.Nics.Count);
    }

    [Theory]
    [InlineData(OperationalStatus.Down, "192.168.1.5")]
    [InlineData(OperationalStatus.NotPresent, null)]
    [InlineData(OperationalStatus.Up, null)]
    [InlineData(OperationalStatus.Up, "169.254.10.1")]
    public void WiredLan_ThatIsNotACandidate_IsStillDetected(OperationalStatus status, string? address)
    {
        using var vm = Build(new FakeSource(Adapter("Ethernet", status: status, address: address)));

        Assert.Equal(1, vm.DetectedWiredLanCount);
        Assert.Equal(0, vm.CandidateNicCount);
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, 1)]
    [InlineData(NetworkInterfaceType.Ethernet3Megabit, 1)]
    [InlineData(NetworkInterfaceType.FastEthernetT, 1)]
    [InlineData(NetworkInterfaceType.FastEthernetFx, 1)]
    [InlineData(NetworkInterfaceType.GigabitEthernet, 1)]
    [InlineData(NetworkInterfaceType.Unknown, 0)]
    [InlineData(NetworkInterfaceType.Ppp, 0)]
    [InlineData(NetworkInterfaceType.Wwanpp, 0)]
    public void OnlyEthernetTypes_AreCounted_WhateverTheCandidateFilterDecides(NetworkInterfaceType type, int detected)
    {
        using var vm = Build(new FakeSource(Adapter("Adapter", type)));

        Assert.Equal(detected, vm.DetectedWiredLanCount);
        // Core's filter accepts these types as candidates; that decision is unchanged.
        Assert.Equal(1, vm.CandidateNicCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(null, 1)]
    public void HardwareFlag_ExcludesOnlyWhenFalse_AndLeavesTheCandidateAlone(bool? hardware, int detected)
    {
        // A name Core's virtual patterns do not recognise.
        using var vm = Build(new FakeSource(Adapter("Ethernet 9", hardware: hardware)));

        Assert.Equal(detected, vm.DetectedWiredLanCount);
        Assert.Equal(1, vm.CandidateNicCount);
        Assert.False(Assert.Single(vm.Nics).Nic.IsVirtual);
    }

    [Theory]
    [InlineData("vEthernet (WSL)", NetworkInterfaceType.Ethernet)]
    [InlineData("Tailscale", NetworkInterfaceType.Ethernet)]
    [InlineData("Wi-Fi", NetworkInterfaceType.Wireless80211)]
    [InlineData("Adapter", NetworkInterfaceType.Unknown)]
    public void HardwareFlagTrue_DoesNotOverrideTheOtherExclusions(string name, NetworkInterfaceType type)
    {
        using var vm = Build(new FakeSource(Adapter(name, type, hardware: true)));

        Assert.Equal(0, vm.DetectedWiredLanCount);
    }

    [Theory]
    [InlineData(OperationalStatus.Down, "192.168.1.5")]
    [InlineData(OperationalStatus.NotPresent, null)]
    [InlineData(OperationalStatus.Up, null)]
    public void HardwareWiredLan_ThatIsNotACandidate_IsStillDetected(OperationalStatus status, string? address)
    {
        using var vm = Build(new FakeSource(
            Adapter("Ethernet", status: status, address: address, hardware: true)));

        Assert.Equal(1, vm.DetectedWiredLanCount);
        Assert.Equal(0, vm.CandidateNicCount);
    }

    [Fact]
    public void CandidatePolicy_DoesNotChangeTheDetectedCount()
    {
        var source = new FakeSource(
            Adapter("Ethernet"),
            Adapter("Ethernet 2", status: OperationalStatus.Down),
            Adapter("Wi-Fi", NetworkInterfaceType.Wireless80211));
        using var vm = Build(source, options: new AdapterFilterOptions { IncludeDown = true, IncludeWireless = true });

        Assert.Equal(2, vm.DetectedWiredLanCount);
        Assert.Equal(3, vm.CandidateNicCount);
    }

    [Fact]
    public void EmptyInventory_IsZero()
    {
        using var vm = Build(new FakeSource());

        Assert.Equal(0, vm.DetectedWiredLanCount);
        Assert.Equal(0, vm.CandidateNicCount);
        Assert.False(vm.HasNics);
    }

    [Fact]
    public void Refresh_UpdatesTheCount_AndNotifiesOnlyWhatChanged()
    {
        var source = new FakeSource(Adapter("Ethernet"));
        using var vm = Build(source);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        source.Adapters = new[] { Adapter("Ethernet"), Adapter("Ethernet 2", status: OperationalStatus.Down) };
        vm.Refresh();

        Assert.Equal(2, vm.DetectedWiredLanCount);
        Assert.Equal(1, vm.CandidateNicCount);
        Assert.Single(changed, nameof(vm.DetectedWiredLanCount));
        Assert.DoesNotContain(nameof(vm.CandidateNicCount), changed);

        // Losing the link removes the candidate but not the adapter.
        changed.Clear();
        source.Adapters = new[]
        {
            Adapter("Ethernet", status: OperationalStatus.Down),
            Adapter("Ethernet 2", status: OperationalStatus.Down),
        };
        vm.Refresh();

        Assert.Equal(2, vm.DetectedWiredLanCount);
        Assert.Equal(0, vm.CandidateNicCount);
        Assert.DoesNotContain(nameof(vm.DetectedWiredLanCount), changed);

        source.Adapters = Array.Empty<AdapterDescriptor>();
        vm.Refresh();

        Assert.Equal(0, vm.DetectedWiredLanCount);
    }

    [Fact]
    public void ServiceSnapshots_DoNotChangeTheCount()
    {
        var service = new MockServiceConnection();
        using var vm = Build(new FakeSource(
            Adapter("Ethernet"), Adapter("Ethernet 2", status: OperationalStatus.Down)), service);

        service.Push(ServiceSnapshot.Unavailable());

        Assert.Equal(2, vm.DetectedWiredLanCount);
        Assert.Equal(1, vm.CandidateNicCount);
    }

    [Fact]
    public void ServiceLiveView_ChangesTheCandidateCountOnly()
    {
        var service = new MockServiceConnection(ServiceSnapshot.Unavailable());
        using var vm = Build(new FakeSource(
            Adapter("Ethernet"), Adapter("Ethernet 2", status: OperationalStatus.Down)), service);
        Assert.Equal(1, vm.CandidateNicCount);

        service.Push(new ServiceSnapshot
        {
            Availability = ServiceAvailability.Connected,
            ServiceNics = new[]
            {
                new IpcNicInfo { Name = "Ethernet", Description = "", IsCandidate = true },
                new IpcNicInfo { Name = "Ethernet 2", Description = "", IsCandidate = true },
            },
        });

        Assert.Equal(2, vm.CandidateNicCount);
        Assert.Equal(2, vm.DetectedWiredLanCount);
    }

    [Theory]
    [InlineData(AppLanguage.Japanese, "検出した物理有線 LAN 数", "物理候補 NIC 数")]
    [InlineData(AppLanguage.English, "Physical wired LANs detected", "Physical candidate NICs")]
    public void Labels_DistinguishDetectedFromCandidates(AppLanguage language, string detected, string candidates)
    {
        var loc = new LocalizationManager(language);

        Assert.Equal(detected, loc.Get("Dashboard.DetectedWiredLanCount"));
        Assert.Equal(candidates, loc.Get("Dashboard.CandidateNicCount"));
    }
}
