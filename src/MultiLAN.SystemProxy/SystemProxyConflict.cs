namespace MultiLAN.SystemProxy;

/// <summary>Why VELOCIX refuses to apply its proxy (issue scope: never overwrite an existing setting).</summary>
public enum SystemProxyConflictKind
{
    /// <summary>No conflict — applying is allowed (subject to the pending-backup guard).</summary>
    None,

    /// <summary>An explicit proxy is already enabled (ProxyEnable=1).</summary>
    ExistingProxy,

    /// <summary>A PAC / automatic configuration script is set (AutoConfigURL); it takes precedence.</summary>
    PacScript,

    /// <summary>WPAD auto-detection is on (AutoDetect=1); it takes precedence and could assign a proxy.</summary>
    AutoDetectEnabled,

    /// <summary>
    /// An organization policy manages proxy settings (proxy-related values under the
    /// Policies\...\Internet Settings hives). VELOCIX stops instead of fighting managed settings.
    /// </summary>
    OrganizationPolicy,

    /// <summary>
    /// ProxySettingsPerUser=0 forces machine-wide proxy settings: WinINET ignores HKCU and only
    /// elevated processes may change the proxy, so the per-user one-click flow cannot apply.
    /// </summary>
    PerMachineProxyPolicy,
}

/// <summary>
/// A detected conflict. <see cref="Detail"/> describes the CURRENT values for display and is
/// credential-masked (never contains ProxyUser/ProxyPass — those values are never read).
/// The GUI localizes the <see cref="Kind"/> and appends <see cref="Detail"/>.
/// </summary>
/// <param name="Kind">What was detected.</param>
/// <param name="Detail">Masked description of the current/conflicting setting; empty when none.</param>
public sealed record SystemProxyConflict(SystemProxyConflictKind Kind, string Detail = "")
{
    public static SystemProxyConflict None { get; } = new(SystemProxyConflictKind.None);
}

/// <summary>
/// Pure conflict detection (VELO-54, docs/adr/0014): decides whether the per-user WinINET
/// proxy can be applied without overwriting anything the user or an administrator configured.
///
/// WinINET precedence makes the PAC / AutoDetect / policy checks functional necessities, not
/// just politeness: when auto-detection or a PAC script is configured it wins over a fixed
/// proxy server, so applying anyway would be silently ineffective — and when a policy manages
/// the settings, overwriting them would fight the organization.
/// </summary>
public static class SystemProxyConflictDetector
{
    /// <summary>Returns the conflict that blocks applying, or <see cref="SystemProxyConflict.None"/>.</summary>
    public static SystemProxyConflict Detect(WinINETProxySnapshot current, OrganizationPolicyState policy)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(policy);

        // 1. Organization policy first — managed settings must never be overwritten, and
        //    ProxySettingsPerUser=0 makes the per-user flow structurally impossible.
        if (policy.PerMachineProxyForced)
            return new SystemProxyConflict(SystemProxyConflictKind.PerMachineProxyPolicy,
                "ProxySettingsPerUser=0 (proxy settings are forced machine-wide by policy)");

        if (policy.HasProxyRelatedValues)
            return new SystemProxyConflict(SystemProxyConflictKind.OrganizationPolicy,
                "policy values: " + string.Join(", ", policy.ProxyRelatedValues.Order(StringComparer.OrdinalIgnoreCase)));

        // 2. An explicit proxy is already on — overwriting it would redirect the user's traffic.
        if (current.ProxyEnable == 1)
            return new SystemProxyConflict(SystemProxyConflictKind.ExistingProxy,
                "ProxyEnable=1, ProxyServer=" + (SystemProxyText.MaskProxyServer(current.ProxyServer) ?? "<empty>"));

        // 3. PAC script — takes precedence over a fixed proxy in WinINET.
        if (!string.IsNullOrEmpty(current.AutoConfigURL))
            return new SystemProxyConflict(SystemProxyConflictKind.PacScript,
                "AutoConfigURL=" + (SystemProxyText.MaskUrlUserInfo(current.AutoConfigURL) ?? ""));

        // 4. WPAD auto-detection — takes precedence and could assign a proxy of its own.
        if (current.AutoDetect == 1)
            return new SystemProxyConflict(SystemProxyConflictKind.AutoDetectEnabled,
                "AutoDetect=1");

        return SystemProxyConflict.None;
    }
}