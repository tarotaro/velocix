using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Net;

/// <summary>A concrete (NIC name, source IP, ifIndex) tuple used to pin a connection to one adapter.</summary>
public sealed record NicBinding(string NicName, IPAddress LocalAddress, int InterfaceIndex)
{
    public AddressFamily Family => LocalAddress.AddressFamily;

    /// <summary>Builds a binding from an adapter's first usable IPv4 address (the Phase 1 primary path).</summary>
    public static NicBinding? FromAdapterIPv4(AdapterInfo adapter) =>
        FromAdapter(adapter, AddressFamily.InterNetwork);

    /// <summary>
    /// Builds a binding from an adapter's first usable IPv6 address. Link-local
    /// (<c>fe80::/10</c>) addresses are skipped, mirroring the IPv4 auto-config exclusion,
    /// because they need an explicit scope id and are not a usable global egress source.
    /// </summary>
    public static NicBinding? FromAdapterIPv6(AdapterInfo adapter) =>
        FromAdapter(adapter, AddressFamily.InterNetworkV6);

    /// <summary>
    /// Common, family-safe selection entry used by both TCP and UDP paths: returns a
    /// binding for the adapter's first usable address of <paramref name="family"/>, pairing
    /// it with the matching interface index (IPv4 vs IPv6 ifIndex) so the correct
    /// *_UNICAST_IF byte-order contract applies downstream. Returns null when the adapter
    /// has no usable address in that family. Only IPv4 and IPv6 are supported.
    /// </summary>
    public static NicBinding? FromAdapter(AdapterInfo adapter, AddressFamily family)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        foreach (var addr in adapter.Descriptor.UnicastAddresses)
        {
            if (addr.Address.AddressFamily != family)
                continue;
            if (!IsUsableSource(addr.Address))
                continue;

            int ifIndex = family switch
            {
                AddressFamily.InterNetwork => adapter.Descriptor.IPv4InterfaceIndex,
                AddressFamily.InterNetworkV6 => adapter.Descriptor.IPv6InterfaceIndex,
                _ => 0,
            };
            return new NicBinding(adapter.Name, addr.Address, ifIndex);
        }
        return null;
    }

    private static bool IsUsableSource(IPAddress address) => address.AddressFamily switch
    {
        // IPv4 link-local / APIPA (169.254.0.0/16) is not a usable egress source.
        AddressFamily.InterNetwork =>
            !address.ToString().StartsWith("169.254.", StringComparison.Ordinal),
        // IPv6 link-local (fe80::/10) needs a scope id and is not a global egress source.
        AddressFamily.InterNetworkV6 => !address.IsIPv6LinkLocal,
        _ => false,
    };
}
