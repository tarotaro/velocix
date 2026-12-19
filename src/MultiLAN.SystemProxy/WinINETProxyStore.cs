using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace MultiLAN.SystemProxy;

/// <summary>
/// The production <see cref="IWinINETProxyStore"/> (VELO-54, docs/adr/0014): the per-user
/// WinINET proxy values under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings</c> plus the
/// wininet settings-change broadcast. This is the ONLY type in the whole product that
/// writes Windows network settings, and it writes exactly the six per-user WinINET proxy
/// values — never routes, DNS, adapters, firewall, WinHTTP, machine-wide settings or the
/// IE connection-settings cache (DefaultConnectionSettings).
///
/// Per-user HKCU access needs no elevation. When an organization policy forces machine-wide
/// proxy settings (ProxySettingsPerUser=0) the write would be ignored by WinINET — that case
/// is detected up front as a conflict (<see cref="SystemProxyConflictDetector"/>) and never
/// reaches a write here.
///
/// Windows-only: every entry point throws PlatformNotSupportedException elsewhere; the class
/// is annotated [SupportedOSPlatform("windows")] so analyzers catch misuse at compile time.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinINETProxyStore : IWinINETProxyStore
{
    /// <summary>The per-user WinINET settings key (relative to HKCU).</summary>
    public const string UserKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>The machine-wide organization-policy key (relative to HKLM).</summary>
    public const string MachinePolicyKeyPath = @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>The user organization-policy key (relative to HKCU).</summary>
    public const string UserPolicyKeyPath = @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings";

    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    [DllImport("wininet.dll", SetLastError = true, ExactSpelling = true)]
    [SupportedOSPlatform("windows")]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public WinINETProxySnapshot ReadCurrent()
    {
        EnsureWindows();
        using RegistryKey key = OpenUserKey(writable: false);
        return new WinINETProxySnapshot
        {
            ProxyEnable = ReadDword(key, WinINETProxySnapshot.ProxyEnableValueName),
            ProxyEnablePresent = key.GetValueNames().Contains(WinINETProxySnapshot.ProxyEnableValueName, StringComparer.OrdinalIgnoreCase),
            ProxyServer = ReadString(key, WinINETProxySnapshot.ProxyServerValueName),
            ProxyLegacy = ReadString(key, WinINETProxySnapshot.ProxyLegacyValueName),
            ProxyOverride = ReadString(key, WinINETProxySnapshot.ProxyOverrideValueName),
            AutoConfigURL = ReadString(key, WinINETProxySnapshot.AutoConfigURLValueName),
            AutoDetect = ReadDword(key, WinINETProxySnapshot.AutoDetectValueName),
            AutoDetectPresent = key.GetValueNames().Contains(WinINETProxySnapshot.AutoDetectValueName, StringComparer.OrdinalIgnoreCase),
        };
    }

    public OrganizationPolicyState ReadOrganizationPolicy()
    {
        EnsureWindows();
        var names = new List<string>();
        bool perMachine = false;

        foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            string path = hive == RegistryHive.LocalMachine ? MachinePolicyKeyPath : UserPolicyKeyPath;
            using RegistryKey? key = OpenPolicyKey(hive, path, writable: false);
            if (key is null) continue;

            foreach (string valueName in key.GetValueNames())
            {
                if (!OrganizationPolicyState.ProxyRelatedValueNames.Contains(valueName, StringComparer.OrdinalIgnoreCase))
                    continue;
                names.Add(valueName);
                if (valueName.Equals("ProxySettingsPerUser", StringComparison.OrdinalIgnoreCase)
                    && ReadDword(key, valueName) == 0)
                    perMachine = true;
            }
        }

        // Key existence is reported for diagnostics; a key with no proxy-related values is normal.
        bool machineExists = PolicyKeyExists(RegistryHive.LocalMachine, MachinePolicyKeyPath);
        bool userExists = PolicyKeyExists(RegistryHive.CurrentUser, UserPolicyKeyPath);
        return OrganizationPolicyState.FromScan(machineExists, userExists, names, perMachine);
    }

    public void ApplyCurrent(WinINETProxySnapshot target)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(target);

        using RegistryKey key = OpenUserKey(writable: true);

        // Ordering contract: an enabled proxy must never point at a stale/missing server, so
        // the server value is written BEFORE ProxyEnable=1; when disabling, ProxyEnable=0 goes
        // first so no app keeps using a proxy that is about to change underneath it.
        if (target.ProxyEnable == 1)
        {
            WriteString(key, WinINETProxySnapshot.ProxyServerValueName, target.ProxyServer);
            WriteDword(key, WinINETProxySnapshot.ProxyEnableValueName, target.ProxyEnable, target.ProxyEnablePresent);
        }
        else
        {
            WriteDword(key, WinINETProxySnapshot.ProxyEnableValueName, target.ProxyEnable, target.ProxyEnablePresent);
            WriteString(key, WinINETProxySnapshot.ProxyServerValueName, target.ProxyServer);
        }

        WriteString(key, WinINETProxySnapshot.ProxyLegacyValueName, target.ProxyLegacy);
        WriteString(key, WinINETProxySnapshot.ProxyOverrideValueName, target.ProxyOverride);
        WriteString(key, WinINETProxySnapshot.AutoConfigURLValueName, target.AutoConfigURL);
        WriteDword(key, WinINETProxySnapshot.AutoDetectValueName, target.AutoDetect, target.AutoDetectPresent);
    }

    public void NotifySettingsChanged()
    {
        EnsureWindows();
        // Best effort by contract: the settings are already on disk; a failed broadcast only
        // delays apps that would otherwise pick the change up on their own schedule.
        try
        {
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // wininet unavailable — nothing to broadcast; the caller already wrote the values.
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The WinINET system proxy is a Windows-only setting.");
    }

    private static RegistryKey OpenUserKey(bool writable)
        => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
            .OpenSubKey(UserKeyPath, writable)
        ?? throw new InvalidOperationException($"The user WinINET settings key '{UserKeyPath}' could not be opened.");

    private static RegistryKey? OpenPolicyKey(RegistryHive hive, string path, bool writable)
    {
        try
        {
            return RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(path, writable);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return null; // a policy key we cannot read is treated as "no policy found"
        }
    }

    private static bool PolicyKeyExists(RegistryHive hive, string path)
    {
        try
        {
            using RegistryKey? key = RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(path, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? ReadString(RegistryKey key, string name)
    {
        if (!key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        object? raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return raw switch
        {
            null => null,
            string s => s,
            _ => raw.ToString(), // unexpected type: keep a textual form rather than lose the value
        };
    }

    private static int ReadDword(RegistryKey key, string name)
    {
        if (!key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return 0;
        object? raw = key.GetValue(name);
        return raw is int i ? i : 0;
    }

    private static void WriteString(RegistryKey key, string name, string? value)
    {
        if (value is null) DeleteValue(key, name);
        else key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void WriteDword(RegistryKey key, string name, int value, bool present)
    {
        if (!present) DeleteValue(key, name);
        else key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void DeleteValue(RegistryKey key, string name)
    {
        try
        {
            if (key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
                key.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            // A value we cannot delete: the caller's read-back verification will catch the
            // mismatch and roll back / report — never swallow it silently here.
            throw new UnauthorizedAccessException($"Could not delete WinINET value '{name}'.", ex);
        }
    }
}