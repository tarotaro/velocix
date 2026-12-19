namespace MultiLAN.SystemProxy;

/// <summary>
/// Read-only view of the WinINET group-policy hives (VELO-54, docs/adr/0014):
/// <c>HKLM\SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings</c> and the
/// same key under HKCU. A key existing with no proxy-related values is normal (Windows itself
/// creates it with unrelated values such as CallLegacyWCMPolicies), so only the PROXY-RELATED
/// VALUE NAMES matter for conflict detection.
///
/// Only value NAMES are recorded — never values. A policy can carry plaintext credentials
/// (ProxyUser/ProxyPass); those must never reach logs, messages or the GUI.
/// </summary>
public sealed class OrganizationPolicyState
{
    /// <summary>
    /// Policy value names that affect WinINET proxy behaviour. Presence of any of these (except
    /// the benign ProxySettingsPerUser=1 marker) is an organization-policy conflict.
    /// </summary>
    public static IReadOnlyList<string> ProxyRelatedValueNames { get; } = new[]
    {
        "Proxy",
        "ProxyEnable",
        "ProxyServer",
        "ProxyOverride",
        "ProxyBypassForLocal",
        "ProxyUser",
        "ProxyPass",
        "AutoConfigURL",
        "AutoDetect",
        "ProxySettingsPerUser",
    };

    private OrganizationPolicyState(
        bool machineKeyExists,
        bool userKeyExists,
        IReadOnlyList<string> proxyRelatedValues,
        bool perMachineProxyForced)
    {
        MachineKeyExists = machineKeyExists;
        UserKeyExists = userKeyExists;
        ProxyRelatedValues = proxyRelatedValues;
        PerMachineProxyForced = perMachineProxyForced;
    }

    /// <summary>A state where neither policy hive could be read (treated as "no policy found").</summary>
    public static OrganizationPolicyState Unknown { get; } =
        new(false, false, Array.Empty<string>(), false);

    /// <summary>True when the HKLM policy key exists (regardless of its values).</summary>
    public bool MachineKeyExists { get; }

    /// <summary>True when the HKCU policy key exists (regardless of its values).</summary>
    public bool UserKeyExists { get; }

    /// <summary>
    /// Proxy-related policy value names found in either hive (names only, never values).
    /// Empty on a normally unmanaged machine.
    /// </summary>
    public IReadOnlyList<string> ProxyRelatedValues { get; }

    /// <summary>
    /// True when ProxySettingsPerUser=0 is set (proxy is forced machine-wide: WinINET then
    /// ignores HKCU and only elevated processes can change it — VELOCIX's per-user flow cannot
    /// apply, which is reported as a conflict instead of a silent no-op).
    /// </summary>
    public bool PerMachineProxyForced { get; }

    /// <summary>True when any proxy-related policy value was found.</summary>
    public bool HasProxyRelatedValues => ProxyRelatedValues.Count > 0;

    /// <summary>Builds a state from the raw scan results (used by the store and by tests).</summary>
    public static OrganizationPolicyState FromScan(
        bool machineKeyExists,
        bool userKeyExists,
        IEnumerable<string> proxyRelatedValueNames,
        bool perMachineProxyForced)
        => new(machineKeyExists, userKeyExists, proxyRelatedValueNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), perMachineProxyForced);
}