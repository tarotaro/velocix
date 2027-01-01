using System.Net;
using System.Net.NetworkInformation;

namespace MultiLAN.Core.Models;

/// <summary>
/// Raw, OS-independent view of a network adapter. Produced by an
/// <see cref="Detection.INetworkAdapterSource"/> and consumed by the (pure,
/// unit-testable) <see cref="Detection.AdapterFilter"/> and the discovery layer.
/// Keeping this separate from the live OS enumeration is what lets the filtering
/// policy be tested without real hardware.
/// </summary>
public sealed class AdapterDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }

    /// <summary>IPv4 interface index (ifIndex). 0 when unknown.</summary>
    public int IPv4InterfaceIndex { get; init; }

    /// <summary>IPv6 interface index (ifIndex). 0 when unknown.</summary>
    public int IPv6InterfaceIndex { get; init; }

    /// <summary>Current Windows NET_LUID for diagnostics. Null when unavailable. Do not persist.</summary>
    public ulong? NetLuid { get; init; }

    /// <summary>
    /// True when the OS reports the adapter is backed by physical hardware (Windows
    /// MIB_IF_ROW2.HardwareInterface). Diagnostics and display only; never used for NIC selection.
    /// Null on non-Windows or when the flag cannot be read.
    /// </summary>
    public bool? HardwareInterface { get; init; }

    public NetworkInterfaceType InterfaceType { get; init; }
    public OperationalStatus OperationalStatus { get; init; }

    /// <summary>Link speed in bits per second (-1 when unknown).</summary>
    public long SpeedBitsPerSecond { get; init; }

    /// <summary>Historical signed MTU: prefer nonzero IPv4, then IPv6, then zero.</summary>
    public int Mtu { get; init; }

    // Windows NlMtu is unsigned, including the loopback value of uint.MaxValue.
    public uint? IPv4Mtu { get; init; }
    public uint? IPv6Mtu { get; init; }

    public string MacAddress { get; init; } = string.Empty;
    public bool IsReceiveOnly { get; init; }

    /// <summary>Cumulative OS error/discard counters (diagnostic only; never used for NIC selection).</summary>
    public AdapterErrorCounters ErrorCounters { get; init; } = AdapterErrorCounters.Unknown;

    /// <summary>Cumulative received packets (unicast + non-unicast). Null when unavailable.</summary>
    public long? ReceivePackets { get; init; }

    /// <summary>Cumulative sent packets (unicast + non-unicast). Null when unavailable.</summary>
    public long? TransmitPackets { get; init; }

    /// <summary>Cumulative received bytes reported by the OS. Null when unavailable.</summary>
    public long? ReceiveBytes { get; init; }

    /// <summary>Cumulative transmitted bytes reported by the OS. Null when unavailable.</summary>
    public long? TransmitBytes { get; init; }

    public IReadOnlyList<IpAddressInfo> UnicastAddresses { get; init; } = Array.Empty<IpAddressInfo>();
    public IReadOnlyList<IPAddress> GatewayAddresses { get; init; } = Array.Empty<IPAddress>();
    public IReadOnlyList<IPAddress> DnsAddresses { get; init; } = Array.Empty<IPAddress>();
}
