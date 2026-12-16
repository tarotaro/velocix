using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Models;

/// <summary>A single unicast address bound to an adapter.</summary>
public sealed record IpAddressInfo(IPAddress Address, int PrefixLength)
{
    public bool IsIPv4 => Address.AddressFamily == AddressFamily.InterNetwork;
    public bool IsIPv6 => Address.AddressFamily == AddressFamily.InterNetworkV6;
}
