using System.Net.NetworkInformation;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Detection;

/// <summary>Policy options for <see cref="AdapterFilter"/>.</summary>
public sealed class AdapterFilterOptions
{
    /// <summary>Include adapters that are not operationally Up.</summary>
    public bool IncludeDown { get; init; }

    /// <summary>Treat wireless (802.11) adapters as candidates. Off by default (indicated as optional in the spec).</summary>
    public bool IncludeWireless { get; init; }

    /// <summary>Require at least one unicast IPv4/IPv6 address to be considered a candidate.</summary>
    public bool RequireUnicastAddress { get; init; } = true;

    /// <summary>
    /// Case-insensitive substrings that mark an adapter as virtual/VPN/tunnel and therefore excluded.
    /// Matched against both Name and Description. Spec: Tailscale, TAP-Windows, WireGuard, Hyper-V,
    /// WSL, VMware, VirtualBox, Docker, Bluetooth PAN, Loopback, other VPNs.
    /// </summary>
    public IReadOnlyList<string> VirtualNamePatterns { get; init; } = DefaultVirtualPatterns;

    public static readonly IReadOnlyList<string> DefaultVirtualPatterns = new[]
    {
        "tailscale", "wintun", "tap-windows", "tap windows", "tap-win", "wireguard",
        "hyper-v", "vethernet", "wsl", "vmware", "virtualbox", "vbox",
        "docker", "bluetooth", "loopback", "pseudo", "miniport",
        "vpn", "openvpn", "zerotier", "softether", "teredo", "isatap", "6to4",
        "nordvpn", "expressvpn", "proton", "anyconnect", "forticlient", "pulse",
        "virtual", "ppp", "wan miniport"
    };
}

/// <summary>
/// Pure (hardware-independent) classification of adapter descriptors into usable
/// physical candidates vs. excluded adapters. Fully unit-testable with synthetic
/// descriptors — no OS calls.
/// </summary>
public static class AdapterFilter
{
    public static AdapterInfo Classify(AdapterDescriptor d, AdapterFilterOptions options)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(options);

        bool isVirtual = IsVirtualByType(d.InterfaceType) || MatchesVirtualPattern(d, options);

        string? reason = DetermineExclusion(d, options, isVirtual);

        return new AdapterInfo
        {
            Descriptor = d,
            IsCandidate = reason is null,
            ExclusionReason = reason ?? string.Empty,
            IsVirtual = isVirtual,
            IsExplicitlySelectable = !isVirtual && (reason is null ||
                (IsWireless(d.InterfaceType) && d.OperationalStatus == OperationalStatus.Up && HasRoutableUnicast(d))),
        };
    }

    public static IReadOnlyList<AdapterInfo> Classify(IEnumerable<AdapterDescriptor> descriptors, AdapterFilterOptions options)
        => descriptors.Select(d => Classify(d, options)).ToList();

    private static string? DetermineExclusion(AdapterDescriptor d, AdapterFilterOptions options, bool isVirtual)
    {
        if (d.InterfaceType == NetworkInterfaceType.Loopback)
            return "loopback interface";

        if (d.InterfaceType is NetworkInterfaceType.Tunnel)
            return "tunnel interface";

        if (isVirtual)
            return "virtual/VPN adapter";

        bool isWireless = IsWireless(d.InterfaceType);
        if (isWireless && !options.IncludeWireless)
            return "wireless excluded by default (use --include-wireless)";

        if (!options.IncludeDown && d.OperationalStatus != OperationalStatus.Up)
            return $"not up ({d.OperationalStatus})";

        if (options.RequireUnicastAddress && !HasRoutableUnicast(d))
            return "no routable unicast address";

        return null;
    }

    private static bool IsVirtualByType(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Tunnel => true,
        NetworkInterfaceType.Loopback => true,
        _ => false,
    };

    private static bool IsWireless(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Wireless80211 => true,
        _ => false,
    };

    private static bool MatchesVirtualPattern(AdapterDescriptor d, AdapterFilterOptions options)
    {
        foreach (string pattern in options.VirtualNamePatterns)
        {
            if (d.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
                d.Description.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasRoutableUnicast(AdapterDescriptor d)
    {
        foreach (var a in d.UnicastAddresses)
        {
            if (a.Address.IsIPv6LinkLocal) continue;
            if (a.IsIPv4 && a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)) continue; // IPv4 link-local
            return true;
        }
        return false;
    }
}
