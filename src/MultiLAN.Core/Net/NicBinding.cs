using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Net;

/// <summary>A concrete (NIC name, source IP, ifIndex) tuple used to pin a connection to one adapter.</summary>
public sealed record NicBinding(string NicName, IPAddress LocalAddress, int InterfaceIndex)
{
    public AddressFamily Family => LocalAddress.AddressFamily;

    /// <summary>Builds a binding from an adapter's first usable IPv4 address (the Phase 1 primary path).</summary>
    public static NicBinding? FromAdapterIPv4(AdapterInfo adapter)
    {
        foreach (var addr in adapter.Descriptor.UnicastAddresses)
        {
            if (addr.IsIPv4 && !addr.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                return new NicBinding(adapter.Name, addr.Address, adapter.Descriptor.IPv4InterfaceIndex);
        }
        return null;
    }
}
