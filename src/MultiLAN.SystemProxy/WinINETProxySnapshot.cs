namespace MultiLAN.SystemProxy;

/// <summary>
/// A point-in-time snapshot of the per-user WinINET proxy values under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings</c>
/// (VELO-54, docs/adr/0014). This is the complete set of values VELOCIX may read or write —
/// the issue scope limits changes to the WinINET proxy only.
///
/// Presence is part of the model: a registry value that does not exist and one that exists
/// with an empty string are different states, and restoring must reproduce the exact original
/// state (value deleted again when it was absent). String properties are <c>null</c> when the
/// value was absent; <see cref="ProxyEnable"/> / <see cref="AutoDetect"/> are 0 when absent,
/// with the <c>*Present</c> flags recording the difference.
///
/// <see cref="ProxyServer"/> holds the whole value verbatim, including the per-protocol form
/// (<c>http=...;https=...;ftp=...;socks=...</c>) — the backup/restore must not reinterpret it.
/// It may contain embedded credentials (<c>user:pass@host:port</c>); display/log paths must
/// pass it through <see cref="SystemProxyText.MaskProxyServer"/> first.
/// </summary>
public sealed class WinINETProxySnapshot
{
    /// <summary>Registry value name for the proxy on/off switch (REG_DWORD).</summary>
    public const string ProxyEnableValueName = "ProxyEnable";

    /// <summary>Registry value name for the proxy server list (REG_SZ).</summary>
    public const string ProxyServerValueName = "ProxyServer";

    /// <summary>Legacy registry value name for the proxy server (REG_SZ), kept verbatim when present.</summary>
    public const string ProxyLegacyValueName = "Proxy";

    /// <summary>Registry value name for the bypass/exception list (REG_SZ).</summary>
    public const string ProxyOverrideValueName = "ProxyOverride";

    /// <summary>Registry value name for the PAC script URL (REG_SZ).</summary>
    public const string AutoConfigURLValueName = "AutoConfigURL";

    /// <summary>Registry value name for WPAD auto-detection (REG_DWORD).</summary>
    public const string AutoDetectValueName = "AutoDetect";

    /// <summary>All six value names VELOCIX reads/writes, in a stable order.</summary>
    public static IReadOnlyList<string> ManagedValueNames { get; } = new[]
    {
        ProxyEnableValueName,
        ProxyServerValueName,
        ProxyLegacyValueName,
        ProxyOverrideValueName,
        AutoConfigURLValueName,
        AutoDetectValueName,
    };

    /// <summary>A snapshot where none of the managed values exist (the cleanest possible state).</summary>
    public static WinINETProxySnapshot Empty { get; } = new()
    {
        ProxyEnable = 0,
        ProxyEnablePresent = false,
        AutoDetectPresent = false,
    };

    /// <summary>ProxyEnable (REG_DWORD); 0 when the value is absent. 1 = explicit proxy on.</summary>
    public required int ProxyEnable { get; init; }

    /// <summary>True when ProxyEnable exists in the registry (vs. absent, which reads as 0).</summary>
    public required bool ProxyEnablePresent { get; init; }

    /// <summary>ProxyServer (REG_SZ) verbatim; null when absent. May carry per-protocol entries and credentials.</summary>
    public string? ProxyServer { get; init; }

    /// <summary>Legacy Proxy (REG_SZ) verbatim; null when absent. Kept untouched by apply/restore.</summary>
    public string? ProxyLegacy { get; init; }

    /// <summary>ProxyOverride (REG_SZ) bypass list verbatim; null when absent. The user's exceptions are preserved.</summary>
    public string? ProxyOverride { get; init; }

    /// <summary>AutoConfigURL (REG_SZ) PAC script URL verbatim; null when absent.</summary>
    public string? AutoConfigURL { get; init; }

    /// <summary>AutoDetect (REG_DWORD); 0 when absent. 1 = WPAD auto-detection on.</summary>
    public int AutoDetect { get; init; }

    /// <summary>True when AutoDetect exists in the registry (vs. absent, which reads as 0).</summary>
    public required bool AutoDetectPresent { get; init; }

    /// <summary>True when the snapshot has the VELOCIX proxy applied on the given server string.</summary>
    public bool MatchesAppliedServer(string server)
        => ProxyEnable == 1 && string.Equals(ProxyServer, server, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Value equality over all six values INCLUDING presence — used to verify a restore
    /// reproduced the original state exactly.
    /// </summary>
    public bool DeepEquals(WinINETProxySnapshot? other)
        => other is not null
        && ProxyEnable == other.ProxyEnable
        && ProxyEnablePresent == other.ProxyEnablePresent
        && string.Equals(ProxyServer, other.ProxyServer, StringComparison.Ordinal)
        && string.Equals(ProxyLegacy, other.ProxyLegacy, StringComparison.Ordinal)
        && string.Equals(ProxyOverride, other.ProxyOverride, StringComparison.Ordinal)
        && string.Equals(AutoConfigURL, other.AutoConfigURL, StringComparison.Ordinal)
        && AutoDetect == other.AutoDetect
        && AutoDetectPresent == other.AutoDetectPresent;

    public WinINETProxySnapshot Clone() => new()
    {
        ProxyEnable = ProxyEnable,
        ProxyEnablePresent = ProxyEnablePresent,
        ProxyServer = ProxyServer,
        ProxyLegacy = ProxyLegacy,
        ProxyOverride = ProxyOverride,
        AutoConfigURL = AutoConfigURL,
        AutoDetect = AutoDetect,
        AutoDetectPresent = AutoDetectPresent,
    };

    public override string ToString()
        => $"ProxyEnable={(ProxyEnablePresent ? ProxyEnable.ToString() : "<absent>")}, " +
           $"ProxyServer={SystemProxyText.MaskProxyServer(ProxyServer) ?? "<absent>"}, " +
           $"ProxyOverride={(ProxyOverride is null ? "<absent>" : "\"" + ProxyOverride + "\"")}, " +
           $"AutoConfigURL={(AutoConfigURL is null ? "<absent>" : "\"" + AutoConfigURL + "\"")}, " +
           $"AutoDetect={(AutoDetectPresent ? AutoDetect.ToString() : "<absent>")}";
}