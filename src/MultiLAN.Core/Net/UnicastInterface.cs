using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>
/// Computes the socket-option payload for binding egress to a specific interface
/// via IP_UNICAST_IF / IPV6_UNICAST_IF.
///
/// Byte order (per Microsoft socket-option docs, confirmed in Phase 0 findings):
///   IPv4 IP_UNICAST_IF   -> interface index in NETWORK byte order (htonl).
///   IPv6 IPV6_UNICAST_IF -> interface index in HOST byte order.
///
/// bind() alone only fixes the source address; it does not guarantee the egress
/// NIC. Applying *_UNICAST_IF in addition is what pins the outgoing interface.
/// </summary>
public static class UnicastInterface
{
    // Winsock option name values (not exposed as named SocketOptionName enum members).
    public const SocketOptionName IP_UNICAST_IF = (SocketOptionName)31;
    public const SocketOptionName IPV6_UNICAST_IF = (SocketOptionName)31;

    /// <summary>IPv4 option value: ifIndex in network byte order.</summary>
    public static int IPv4OptionValue(int interfaceIndex) => IPAddress.HostToNetworkOrder(interfaceIndex);

    /// <summary>IPv6 option value: ifIndex in host byte order (passed through unchanged).</summary>
    public static int IPv6OptionValue(int interfaceIndex) => interfaceIndex;

    /// <summary>
    /// Applies the appropriate *_UNICAST_IF option to <paramref name="socket"/> for the
    /// given address family and interface index. Returns false (without throwing) when the
    /// platform/socket rejects it, so callers can fall back to bind-only on non-Windows dev hosts.
    /// </summary>
    public static bool TryApply(Socket socket, AddressFamily family, int interfaceIndex)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (interfaceIndex <= 0) return false;

        try
        {
            if (family == AddressFamily.InterNetwork)
                socket.SetSocketOption(SocketOptionLevel.IP, IP_UNICAST_IF, IPv4OptionValue(interfaceIndex));
            else if (family == AddressFamily.InterNetworkV6)
                socket.SetSocketOption(SocketOptionLevel.IPv6, IPV6_UNICAST_IF, IPv6OptionValue(interfaceIndex));
            else
                return false;
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }
}
