using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Models;

/// <summary>A single unicast address bound to an adapter.</summary>
public sealed record IpAddressInfo(IPAddress Address, int PrefixLength)
{
    public bool IsIPv4 => Address.AddressFamily == AddressFamily.InterNetwork;
    public bool IsIPv6 => Address.AddressFamily == AddressFamily.InterNetworkV6;

    internal bool IsUsableSource => Address.AddressFamily switch
    {
        AddressFamily.InterNetwork => !Address.Equals(IPAddress.Any) &&
            !Address.ToString().StartsWith("169.254.", StringComparison.Ordinal),
        // The scope ID is separate from the 16 address bytes, even for a scoped "::".
        AddressFamily.InterNetworkV6 => !Address.IsIPv6LinkLocal &&
            Address.GetAddressBytes().AsSpan().ContainsAnyExcept((byte)0),
        _ => false,
    };
}
