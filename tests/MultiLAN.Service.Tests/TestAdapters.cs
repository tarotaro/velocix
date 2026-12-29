using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Synthetic NIC source for host/IPC tests: real Ethernet candidates on the loopback
/// range (so the engine's data path works on every OS, mirroring Core's loopback tests)
/// plus virtual adapters that must be excluded by Core's filter.
/// </summary>
internal sealed class MutableAdapterSource : INetworkAdapterSource
{
    private readonly List<AdapterDescriptor> _adapters = new();
    public bool FailNextGetAdapters { get; set; }
    public int GetAdaptersCalls { get; private set; }

    public MutableAdapterSource()
    {
        // ifIndex 0 = "unknown": the connector then skips IP_UNICAST_IF pinning and
        // binds source-only, which is exactly the pattern Core's loopback engine tests
        // prove on every OS. Both candidates share 127.0.0.1 like those tests do.
        AddEthernet("ether-a", "Intel 2.5G Ethernet", "127.0.0.1", 0);
        AddEthernet("ether-b", "Realtek 2.5G Ethernet", "127.0.0.1", 0);
        _adapters.Add(new AdapterDescriptor
        {
            Id = "{tailscale}",
            Name = "Tailscale",
            Description = "Tailscale Tunnel",
            IPv4InterfaceIndex = 50,
            IPv6InterfaceIndex = 150,
            InterfaceType = NetworkInterfaceType.Tunnel,
            OperationalStatus = OperationalStatus.Up,
            SpeedBitsPerSecond = -1,
            Mtu = 1280,
            MacAddress = string.Empty,
            UnicastAddresses = new List<IpAddressInfo> { new(IPAddress.Parse("100.64.0.1"), 32) },
        });
    }

    public IReadOnlyList<AdapterDescriptor> GetAdapters()
    {
        GetAdaptersCalls++;
        if (FailNextGetAdapters)
            throw new InvalidOperationException("synthetic enumeration failure");
        return _adapters.ToList();
    }

    public void AddEthernet(string name, string description, string ipv4, int index)
        => _adapters.Add(new AdapterDescriptor
        {
            Id = "{" + name + "}",
            Name = name,
            Description = description,
            IPv4InterfaceIndex = index,
            IPv6InterfaceIndex = index,
            InterfaceType = NetworkInterfaceType.Ethernet,
            OperationalStatus = OperationalStatus.Up,
            SpeedBitsPerSecond = 2_500_000_000,
            Mtu = 1500,
            MacAddress = "00:11:22:33:44:55",
            UnicastAddresses = new List<IpAddressInfo> { new(IPAddress.Parse(ipv4), 24) },
        });

    public void AddWireless(string name, string description, string ipv4, int index)
        => _adapters.Add(new AdapterDescriptor
        {
            Id = "{" + name + "}",
            Name = name,
            Description = description,
            IPv4InterfaceIndex = index,
            IPv6InterfaceIndex = index,
            InterfaceType = NetworkInterfaceType.Wireless80211,
            OperationalStatus = OperationalStatus.Up,
            SpeedBitsPerSecond = 1_000_000_000,
            Mtu = 1500,
            MacAddress = "00:11:22:33:44:66",
            UnicastAddresses = new List<IpAddressInfo> { new(IPAddress.Parse(ipv4), 24) },
        });

    public void Remove(string name) => _adapters.RemoveAll(a => a.Name == name);

    /// <summary>Flips a NIC's reported operational status (link down/up simulation for health tests).</summary>
    public void SetOperationalStatus(string name, OperationalStatus status)
    {
        int i = IndexOf(name);
        AdapterDescriptor old = _adapters[i];
        _adapters[i] = Copy(old, operationalStatus: status);
    }

    /// <summary>Moves a NIC's IPv4 address (DHCP-change simulation for health tests).</summary>
    public void SetAddress(string name, string ipv4)
    {
        int i = IndexOf(name);
        AdapterDescriptor old = _adapters[i];
        _adapters[i] = Copy(old, unicastAddresses: new List<IpAddressInfo> { new(IPAddress.Parse(ipv4), 24) });
    }

    public void SetSpeed(string name, long speed)
    {
        int i = IndexOf(name);
        _adapters[i] = Copy(_adapters[i], speed: speed);
    }

    public void ReverseOrder() => _adapters.Reverse();

    private int IndexOf(string name)
    {
        int i = _adapters.FindIndex(a => a.Name == name);
        if (i < 0) throw new ArgumentException($"unknown adapter '{name}'", nameof(name));
        return i;
    }

    // AdapterDescriptor is init-only; the mutators rebuild the descriptor with one field changed.
    private static AdapterDescriptor Copy(
        AdapterDescriptor source,
        OperationalStatus? operationalStatus = null,
        long? speed = null,
        IReadOnlyList<IpAddressInfo>? unicastAddresses = null)
        => new()
        {
            Id = source.Id,
            Name = source.Name,
            Description = source.Description,
            IPv4InterfaceIndex = source.IPv4InterfaceIndex,
            IPv6InterfaceIndex = source.IPv6InterfaceIndex,
            InterfaceType = source.InterfaceType,
            OperationalStatus = operationalStatus ?? source.OperationalStatus,
            SpeedBitsPerSecond = speed ?? source.SpeedBitsPerSecond,
            Mtu = source.Mtu,
            MacAddress = source.MacAddress,
            IsReceiveOnly = source.IsReceiveOnly,
            UnicastAddresses = unicastAddresses ?? source.UnicastAddresses,
            GatewayAddresses = source.GatewayAddresses,
            DnsAddresses = source.DnsAddresses,
        };
}
