using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Wfp;

public enum WfpAddressFamily { IPv4, IPv6 }
public enum WfpTransportProtocol { Tcp, Udp, Other }
public enum WfpRedirectAction { Bypass, Redirect }

public enum WfpBypassReason
{
    None,
    NonTcp,
    NonTargetProcess,
    Loopback,
    ProxyEndpoint,
    Dns,
    Dhcp,
    Arp,
    Ipv6NeighborDiscovery,
    LanDestination,
    VpnOrTailscale,
    IPv6Disabled,
    RedirectAddressFamilyMismatch,
}

/// <summary>Metadata captured at ALE_AUTH_CONNECT/ALE_BIND time by the future callout.</summary>
public sealed record WfpFlow
{
    public required WfpAddressFamily AddressFamily { get; init; }
    public required WfpTransportProtocol Protocol { get; init; }
    public required string LocalAddress { get; init; }
    public required int LocalPort { get; init; }
    public required string RemoteAddress { get; init; }
    public required int RemotePort { get; init; }
    public required int ProcessId { get; init; }
    public required string ProcessPath { get; init; }
    public bool IsLoopback { get; init; }
    public bool IsProxyProcess { get; init; }
    public bool IsProxyEndpoint { get; init; }
    public bool IsLanDestination { get; init; }
    public bool IsVpnOrTailscale { get; init; }
    public bool IsDns { get; init; }
    public bool IsDhcp { get; init; }
    public bool IsArp { get; init; }
    public bool IsIpv6NeighborDiscovery { get; init; }
}

public sealed record WfpRedirectOptions
{
    public required string RedirectAddress { get; init; }
    public required int RedirectPort { get; init; }
    public required IReadOnlySet<string> TargetProcessPaths { get; init; }
    public bool EnableIpv6 { get; init; }
}

public sealed record WfpRedirectDecision
{
    public required WfpRedirectAction Action { get; init; }
    public required WfpBypassReason BypassReason { get; init; }
    public required string OriginalAddress { get; init; }
    public required int OriginalPort { get; init; }
    public string? RedirectAddress { get; init; }
    public int? RedirectPort { get; init; }
}

/// <summary>
/// Pure policy seam for the WFP callout. It does not register filters, alter routes, or open sockets.
/// The kernel implementation must preserve OriginalAddress/OriginalPort in redirect state.
/// </summary>
public sealed class WfpRedirectPolicy
{
    private readonly WfpRedirectOptions _options;

    public WfpRedirectPolicy(WfpRedirectOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RedirectAddress)) throw new ArgumentException("Redirect address is required.", nameof(options));
        if (!IPAddress.TryParse(options.RedirectAddress, out _)) throw new ArgumentException("Redirect address must be a valid IP address.", nameof(options));
        if (options.RedirectPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(options), "Redirect port must be 1024..65535.");
        if (options.TargetProcessPaths is null) throw new ArgumentException("Target process paths are required.", nameof(options));
        _options = options;
    }

    public WfpRedirectDecision Decide(WfpFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        var original = new WfpRedirectDecision { Action = WfpRedirectAction.Bypass, BypassReason = WfpBypassReason.None, OriginalAddress = flow.RemoteAddress, OriginalPort = flow.RemotePort };
        WfpBypassReason? reason = flow.Protocol != WfpTransportProtocol.Tcp ? WfpBypassReason.NonTcp : null;
        reason ??= !_options.TargetProcessPaths.Contains(flow.ProcessPath) ? WfpBypassReason.NonTargetProcess : null;
        reason ??= flow.IsLoopback || flow.IsProxyProcess ? WfpBypassReason.Loopback : null;
        reason ??= flow.IsProxyEndpoint ? WfpBypassReason.ProxyEndpoint : null;
        reason ??= flow.IsDns ? WfpBypassReason.Dns : null;
        reason ??= flow.IsDhcp ? WfpBypassReason.Dhcp : null;
        reason ??= flow.IsArp ? WfpBypassReason.Arp : null;
        reason ??= flow.IsIpv6NeighborDiscovery ? WfpBypassReason.Ipv6NeighborDiscovery : null;
        reason ??= flow.IsLanDestination ? WfpBypassReason.LanDestination : null;
        reason ??= flow.IsVpnOrTailscale ? WfpBypassReason.VpnOrTailscale : null;
        reason ??= flow.AddressFamily == WfpAddressFamily.IPv6 && !_options.EnableIpv6 ? WfpBypassReason.IPv6Disabled : null;
        reason ??= IsRedirectAddressFamilyMismatch(flow.AddressFamily) ? WfpBypassReason.RedirectAddressFamilyMismatch : null;
        return reason is { } bypass ? original with { BypassReason = bypass } : original with { Action = WfpRedirectAction.Redirect, RedirectAddress = _options.RedirectAddress, RedirectPort = _options.RedirectPort };
    }

    private bool IsRedirectAddressFamilyMismatch(WfpAddressFamily flowFamily)
    {
        var redirectFamily = IPAddress.Parse(_options.RedirectAddress).AddressFamily;
        return (flowFamily, redirectFamily) switch
        {
            (WfpAddressFamily.IPv4, AddressFamily.InterNetwork) => false,
            (WfpAddressFamily.IPv6, AddressFamily.InterNetworkV6) => false,
            _ => true,
        };
    }
}
