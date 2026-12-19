using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>What the local proxy does with one destination (VELO-29, docs/adr/0010).</summary>
public enum ProxyRouteDecision
{
    /// <summary>Open the upstream through the NIC-pinned engine (connection-level multi-NIC distribution).</summary>
    Accelerate,

    /// <summary>
    /// Open the upstream with an unbound socket, i.e. exactly as Windows would route it without
    /// VELOCIX (VPN / Tailscale / LAN routes are honoured; no NIC pinning).
    /// </summary>
    Direct,

    /// <summary>Refuse the request (loop prevention only).</summary>
    Reject,
}

/// <summary>Decision plus a short machine-readable reason (logged; never contains payload).</summary>
public sealed record ProxyRouteResult(ProxyRouteDecision Decision, string Reason)
{
    public static ProxyRouteResult Accelerate(string reason = "physical-route") => new(ProxyRouteDecision.Accelerate, reason);
    public static ProxyRouteResult Direct(string reason) => new(ProxyRouteDecision.Direct, reason);
    public static ProxyRouteResult Reject(string reason) => new(ProxyRouteDecision.Reject, reason);
}

/// <summary>
/// Reports which interface Windows would use to reach a destination (GetBestInterfaceEx).
/// Returns null when the route cannot be determined.
/// </summary>
public interface IRouteInspector
{
    int? GetBestInterfaceIndex(IPAddress destination);
}

/// <summary>Immutable configuration of <see cref="DestinationPolicy"/>.</summary>
public sealed class DestinationPolicyOptions
{
    /// <summary>NIC bindings the engine may pin to. Only their address families / interfaces are accelerated.</summary>
    public required IReadOnlyList<NicBinding> Bindings { get; init; }

    /// <summary>
    /// The proxy's own listen endpoint. A request whose destination is this endpoint (or any
    /// local address on the same port) is rejected to prevent a proxy loop.
    /// </summary>
    public required IPEndPoint ProxyListenEndPoint { get; init; }

    /// <summary>
    /// Apply the built-in exclusions (loopback, RFC 1918, CGNAT/Tailscale 100.64/10, link-local,
    /// ULA, multicast, broadcast, reserved; local-only host names and Tailscale MagicDNS).
    /// Default true; tests on loopback switch this off. Loop prevention is never switched off.
    /// </summary>
    public bool UseBuiltInExclusions { get; init; } = true;

    /// <summary>
    /// Test-only escape hatch for a controlled LAN throughput measurement. Production callers
    /// leave this false so private-network traffic stays on normal Windows routing.
    /// </summary>
    public bool AllowPrivateNetworksForTesting { get; init; }

    /// <summary>Additional user-supplied destination networks that always go direct.</summary>
    public IReadOnlyList<IPNetwork> ExcludedNetworks { get; init; } = Array.Empty<IPNetwork>();

    /// <summary>Additional user-supplied host-name suffixes (e.g. "corp.example.com") that always go direct.</summary>
    public IReadOnlyList<string> ExcludedHostSuffixes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Route inspector. When set, a destination is accelerated only if Windows' best route to it
    /// is via one of the bound physical NICs; otherwise (VPN / Tailscale exit node / other
    /// interface / undeterminable route) it goes direct so VELOCIX never bypasses a VPN.
    /// Null = route check disabled (non-Windows tests only).
    /// </summary>
    public IRouteInspector? RouteInspector { get; init; }

    /// <summary>
    /// Whether IPv6 destinations may be NIC-pinned (accelerated). Default <c>false</c>:
    /// VELOCIX pins only IPv4 in this phase (VELO-29/30, ADR 0010), so every IPv6 destination
    /// goes direct via normal Windows routing — a deliberate, fail-safe fallback, not an
    /// accident of the binding builder only producing IPv4 bindings. The gate is applied
    /// independently of the bound address families, so an IPv6 binding accidentally entering
    /// the set can never cause IPv6 traffic to be pinned. Real IPv6 egress-NIC pinning is a
    /// future phase gated on Windows 11 hardware verification; flip this to <c>true</c> only
    /// once that path exists and is validated.
    /// </summary>
    public bool AccelerateIPv6 { get; init; }
}

/// <summary>
/// Decides, per destination, whether a proxied connection is accelerated (NIC-pinned through
/// the engine), sent direct (unbound socket, normal Windows routing) or rejected (loop).
/// Every rule is fail-safe: when in doubt the connection goes direct, never pinned.
/// </summary>
public sealed class DestinationPolicy
{
    private static readonly IPNetwork[] BuiltInPrivateNetworks =
    {
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
    };

    private static readonly IPNetwork[] BuiltInNetworks =
    {
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),   // CGNAT; Tailscale node addresses
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("198.18.0.0/15"),   // benchmarking
        IPNetwork.Parse("224.0.0.0/4"),     // multicast
        IPNetwork.Parse("240.0.0.0/4"),     // reserved + 255.255.255.255 broadcast
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),        // ULA; includes Tailscale fd7a:115c:a1e0::/48
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    };

    private static readonly string[] BuiltInHostSuffixes =
    {
        "localhost", "local", "lan", "home.arpa", "internal", "intranet", "localdomain", "ts.net",
    };

    private readonly DestinationPolicyOptions _options;
    private readonly HashSet<int> _boundInterfaces;
    private readonly HashSet<AddressFamily> _boundFamilies;
    private readonly HashSet<IPAddress> _localAddresses;

    public DestinationPolicy(DestinationPolicyOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Bindings);
        ArgumentNullException.ThrowIfNull(options.ProxyListenEndPoint);
        _boundInterfaces = options.Bindings.Select(b => b.InterfaceIndex).ToHashSet();
        _boundFamilies = options.Bindings.Select(b => b.Family).ToHashSet();
        _localAddresses = options.Bindings.Select(b => b.LocalAddress).ToHashSet();
        _localAddresses.Add(Normalize(options.ProxyListenEndPoint.Address));
    }

    /// <summary>
    /// Host-name stage (before DNS). Returns a Direct result for excluded names, else null
    /// (= decide per resolved address). IP literals are not judged here.
    /// </summary>
    public ProxyRouteResult? EvaluateHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        string h = host.TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0 || IPAddress.TryParse(h, out _)) return null;

        if (_options.UseBuiltInExclusions && !h.Contains('.'))
            return ProxyRouteResult.Direct("excluded-host:single-label");

        if (_options.UseBuiltInExclusions && MatchesSuffix(h, BuiltInHostSuffixes, out string? builtIn))
            return ProxyRouteResult.Direct($"excluded-host:{builtIn}");

        if (MatchesSuffix(h, _options.ExcludedHostSuffixes, out string? user))
            return ProxyRouteResult.Direct($"excluded-host:{user}");

        return null;
    }

    /// <summary>Address stage: decision for one concrete destination endpoint.</summary>
    public ProxyRouteResult Evaluate(IPEndPoint destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        IPAddress address = Normalize(destination.Address);

        if (IsSelf(address, destination.Port))
            return ProxyRouteResult.Reject("loop:proxy-listen-endpoint");

        if (_options.UseBuiltInExclusions)
        {
            if (address.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(address))
                return ProxyRouteResult.Direct("excluded-network:loopback-broadcast");
            if (!_options.AllowPrivateNetworksForTesting && BuiltInPrivateNetworks.Any(net => net.Contains(address)))
                return ProxyRouteResult.Direct("excluded-network:private");
            foreach (IPNetwork net in BuiltInNetworks)
                if (net.Contains(address))
                    return ProxyRouteResult.Direct($"excluded-network:{net}");
        }

        foreach (IPNetwork net in _options.ExcludedNetworks)
            if (net.Contains(address))
                return ProxyRouteResult.Direct($"excluded-network:{net}");

        // IPv6 is never NIC-pinned in this phase (ADR 0010). This explicit gate is applied
        // before the binding-family check so the fallback holds even if an IPv6 binding
        // somehow entered the set — defence in depth, not a side effect of IPv4-only bindings.
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !_options.AccelerateIPv6)
            return ProxyRouteResult.Direct("ipv6-not-accelerated");

        if (!_boundFamilies.Contains(address.AddressFamily))
            return ProxyRouteResult.Direct($"no-binding-for-{(address.AddressFamily == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4")}");

        if (_options.RouteInspector is { } inspector)
        {
            int? index;
            try { index = inspector.GetBestInterfaceIndex(address); }
            catch (Exception) { index = null; }

            if (index is null)
                return ProxyRouteResult.Direct("route-undetermined");
            if (!_boundInterfaces.Contains(index.Value))
                return ProxyRouteResult.Direct($"route-not-bound-nic:if{index.Value}");
        }

        return ProxyRouteResult.Accelerate();
    }

    private bool IsSelf(IPAddress address, int port)
    {
        if (port != _options.ProxyListenEndPoint.Port) return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        return _localAddresses.Contains(address);
    }

    private static bool MatchesSuffix(string host, IEnumerable<string> suffixes, out string? matched)
    {
        foreach (string raw in suffixes)
        {
            string s = raw.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
            if (s.Length == 0) continue;
            if (host == s || host.EndsWith("." + s, StringComparison.Ordinal))
            {
                matched = s;
                return true;
            }
        }
        matched = null;
        return false;
    }

    internal static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
