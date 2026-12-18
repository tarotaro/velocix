using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Decides whether the forward-proxy server (<see cref="ForwardProxyServer"/>) may dial a
/// requested destination address. This is the user-mode safety boundary required by
/// VELO-29: by default it refuses loopback, link-local, multicast/unspecified, private LAN
/// (RFC 1918 / IPv6 ULA) and carrier-grade-NAT (100.64.0.0/10, the range Tailscale assigns)
/// destinations, so the proxy never re-originates loopback/LAN/VPN traffic onto a physical
/// NIC and cannot be looped back onto its own listener. Only genuinely public,
/// internet-routable destinations are accelerated by default.
///
/// Each exclusion has an explicit opt-in (used by tests and advanced setups); nothing is
/// ever opened implicitly. Refusal happens at the proxy layer (an HTTP 403 / SOCKS5 "not
/// allowed" reply); a refused client falls back to its normal connection path. VELOCIX
/// never changes OS routing, the default route, or DNS to enforce this.
/// </summary>
public sealed class ProxyDestinationPolicy
{
    /// <param name="allowLoopback">Permit loopback destinations (127.0.0.0/8, ::1). Default false.</param>
    /// <param name="allowPrivateNetworks">Permit RFC 1918 and IPv6 ULA (fc00::/7) destinations. Default false.</param>
    /// <param name="allowLinkLocal">Permit link-local destinations (169.254.0.0/16, fe80::/10). Default false.</param>
    /// <param name="allowCarrierGradeNat">Permit CGNAT destinations (100.64.0.0/10, e.g. Tailscale). Default false.</param>
    public ProxyDestinationPolicy(
        bool allowLoopback = false,
        bool allowPrivateNetworks = false,
        bool allowLinkLocal = false,
        bool allowCarrierGradeNat = false)
    {
        AllowLoopback = allowLoopback;
        AllowPrivateNetworks = allowPrivateNetworks;
        AllowLinkLocal = allowLinkLocal;
        AllowCarrierGradeNat = allowCarrierGradeNat;
    }

    public bool AllowLoopback { get; }
    public bool AllowPrivateNetworks { get; }
    public bool AllowLinkLocal { get; }
    public bool AllowCarrierGradeNat { get; }

    /// <summary>The default production policy: only public, internet-routable destinations are allowed.</summary>
    public static ProxyDestinationPolicy Default { get; } = new();

    /// <summary>The outcome of evaluating a destination address.</summary>
    public readonly record struct Decision(bool Allowed, string? Reason)
    {
        public static Decision Allow() => new(true, null);
        public static Decision Deny(string reason) => new(false, reason);
    }

    /// <summary>
    /// Evaluates a resolved destination address. IPv4-mapped IPv6 literals are unwrapped so
    /// that, for example, <c>::ffff:127.0.0.1</c> is judged as the loopback it really is.
    /// </summary>
    public Decision Evaluate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        // Unwrap IPv4-mapped IPv6 (::ffff:a.b.c.d) so a mapped literal cannot bypass the
        // IPv4 range checks below.
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IsUnspecified(address))
            return Decision.Deny("destination is the unspecified address");

        if (IsMulticast(address))
            return Decision.Deny("destination is a multicast address");

        if (IPAddress.IsLoopback(address) && !AllowLoopback)
            return Decision.Deny("destination is a loopback address");

        if (IsLinkLocal(address) && !AllowLinkLocal)
            return Decision.Deny("destination is a link-local address");

        if (IsCarrierGradeNat(address) && !AllowCarrierGradeNat)
            return Decision.Deny("destination is a carrier-grade-NAT address (e.g. Tailscale)");

        if (IsPrivate(address) && !AllowPrivateNetworks)
            return Decision.Deny("destination is a private/LAN address");

        return Decision.Allow();
    }

    private static bool IsUnspecified(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool IsMulticast(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6Multicast;
        byte first = address.GetAddressBytes()[0];
        return first is >= 224 and <= 239;
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal;
        byte[] b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254; // 169.254.0.0/16
    }

    private static bool IsCarrierGradeNat(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = address.GetAddressBytes();
        // 100.64.0.0/10 => 100.64.x.x .. 100.127.x.x
        return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Unique local addresses fc00::/7 (fc00::/8 and fd00::/8). Site-local fec0::/10
            // is deprecated but treated as private for safety.
            byte[] v6 = address.GetAddressBytes();
            if ((v6[0] & 0xFE) == 0xFC) return true;
            if (address.IsIPv6SiteLocal) return true;
            return false;
        }

        byte[] b = address.GetAddressBytes();
        return b[0] switch
        {
            10 => true,                               // 10.0.0.0/8
            172 => b[1] is >= 16 and <= 31,           // 172.16.0.0/12
            192 => b[1] == 168,                       // 192.168.0.0/16
            _ => false,
        };
    }
}
