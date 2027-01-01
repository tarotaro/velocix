using System.Net.NetworkInformation;
using MultiLAN.Core.Models;

namespace MultiLAN.Presentation.Nics;

/// <summary>
/// A presentation-friendly projection of a Core <see cref="AdapterInfo"/>. It carries only
/// display fields and is built from Core's classification — the GUI never re-implements NIC
/// detection or the virtual/VPN filtering policy.
///
/// <see cref="ReportedLinkSpeedBitsPerSecond"/> is the OS-reported link speed and is
/// explicitly NOT a measured throughput; measured bandwidth is only ever shown from live
/// service statistics.
/// </summary>
public sealed class NicDisplay
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required bool IsCandidate { get; init; }
    public string ExclusionReason { get; init; } = string.Empty;
    public bool IsVirtual { get; init; }

    /// <summary>
    /// True for wireless (802.11) physical adapters (VELO-56 display). Wireless adapters stay
    /// excluded from candidates by default (Core's filter policy — the GUI does not change
    /// classification); this flag only lets the list label them honestly as Wi-Fi.
    /// </summary>
    public bool IsWireless { get; init; }

    /// <summary>
    /// True for a physical wired LAN adapter: an Ethernet interface type that Core does not judge
    /// virtual and Windows reports neither as lacking hardware, nor as a filter, nor as NotPresent
    /// with no device in the machine. An unknown value excludes nothing, and a true hardware flag
    /// overrides none of the other conditions. Otherwise independent of link state, addresses and
    /// <see cref="IsCandidate"/>. Any other interface type is false rather than assumed to be a LAN.
    /// </summary>
    public bool IsPhysicalWiredLan { get; init; }

    public bool IsExplicitlySelectable { get; init; }

    /// <summary>OS-reported link speed in bits/second; -1 when unknown. NOT a measured value.</summary>
    public long ReportedLinkSpeedBitsPerSecond { get; init; } = -1;

    /// <summary>First routable IPv4/IPv6 address, or empty when none.</summary>
    public string Address { get; init; } = string.Empty;

    /// <summary>Builds a display row from a Core <see cref="AdapterInfo"/> (reuse, not re-classify).</summary>
    /// <param name="hardware">Used only for <see cref="IsPhysicalWiredLan"/>.</param>
    public static NicDisplay FromAdapterInfo(AdapterInfo info, AdapterHardwareFacts hardware = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new NicDisplay
        {
            Name = info.Name,
            Description = info.Description,
            IsCandidate = info.IsCandidate,
            ExclusionReason = info.ExclusionReason,
            IsVirtual = info.IsVirtual,
            IsWireless = info.Descriptor.InterfaceType == NetworkInterfaceType.Wireless80211,
            IsPhysicalWiredLan = !info.IsVirtual
                && IsEthernet(info.Descriptor.InterfaceType)
                && info.Descriptor.HardwareInterface != false
                && hardware.IsHardware != false
                && hardware.IsFilter != true
                && !(info.Descriptor.OperationalStatus == OperationalStatus.NotPresent
                    && hardware.IsDevicePresent == false),
            IsExplicitlySelectable = info.IsExplicitlySelectable,
            ReportedLinkSpeedBitsPerSecond = info.Descriptor.SpeedBitsPerSecond,
            Address = FirstRoutableAddress(info),
        };
    }

    private static bool IsEthernet(NetworkInterfaceType type) => type
        is NetworkInterfaceType.Ethernet
        or NetworkInterfaceType.Ethernet3Megabit
        or NetworkInterfaceType.FastEthernetT
        or NetworkInterfaceType.FastEthernetFx
        or NetworkInterfaceType.GigabitEthernet;

    private static string FirstRoutableAddress(AdapterInfo info)
    {
        foreach (var a in info.Descriptor.UnicastAddresses)
        {
            if (a.Address.IsIPv6LinkLocal) continue;
            string text = a.Address.ToString();
            if (a.IsIPv4 && text.StartsWith("169.254.", StringComparison.Ordinal)) continue;
            return text;
        }
        return string.Empty;
    }
}
