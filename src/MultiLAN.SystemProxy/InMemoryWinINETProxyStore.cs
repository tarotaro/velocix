namespace MultiLAN.SystemProxy;

/// <summary>
/// In-memory <see cref="IWinINETProxyStore"/> for unit tests and the WPF design-time
/// experience (VELO-54). It reproduces the presence semantics of the registry (a value that
/// was never written is absent, not empty) and counts notifications; it NEVER touches a real
/// registry. Production code must use <see cref="WinINETProxyStore"/>.
/// </summary>
public sealed class InMemoryWinINETProxyStore : IWinINETProxyStore
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _policyValues = new(StringComparer.Ordinal)
    {
        ["machine"] = new(StringComparer.OrdinalIgnoreCase),
        ["user"] = new(StringComparer.OrdinalIgnoreCase),
    };
    private readonly Dictionary<string, int> _policyDwords = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Number of <see cref="NotifySettingsChanged"/> calls (tests assert the broadcast).</summary>
    public int NotifyCount { get; private set; }

    /// <summary>True when <see cref="ApplyCurrent"/> should throw on its next call (fault injection).</summary>
    public bool FailNextApply { get; set; }

    /// <summary>
    /// When set, the NEXT <see cref="ApplyCurrent"/> writes this server string instead of the
    /// target's, then the flag clears itself (one-shot fault injection for the
    /// apply-verification mismatch path, so a rollback write stays faithful).
    /// Null = write faithfully.
    /// </summary>
    public string? CorruptProxyServerOnApply { get; set; }

    /// <summary>Seeds the six managed values (only the ones provided become "present").</summary>
    public InMemoryWinINETProxyStore WithValues(
        int? proxyEnable = null,
        string? proxyServer = null,
        string? proxyLegacy = null,
        string? proxyOverride = null,
        string? autoConfigUrl = null,
        int? autoDetect = null)
    {
        if (proxyEnable is int pe) _values[WinINETProxySnapshot.ProxyEnableValueName] = pe;
        if (proxyServer is string ps) _values[WinINETProxySnapshot.ProxyServerValueName] = ps;
        if (proxyLegacy is string pl) _values[WinINETProxySnapshot.ProxyLegacyValueName] = pl;
        if (proxyOverride is string po) _values[WinINETProxySnapshot.ProxyOverrideValueName] = po;
        if (autoConfigUrl is string pac) _values[WinINETProxySnapshot.AutoConfigURLValueName] = pac;
        if (autoDetect is int ad) _values[WinINETProxySnapshot.AutoDetectValueName] = ad;
        return this;
    }

    /// <summary>Seeds a proxy-related policy value name in one of the policy hives.</summary>
    public InMemoryWinINETProxyStore WithPolicyValue(string hive, string valueName, int dwordValue = 1)
    {
        if (!hive.Equals("machine", StringComparison.OrdinalIgnoreCase) &&
            !hive.Equals("user", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("hive must be 'machine' or 'user'", nameof(hive));
        _policyValues[hive.ToLowerInvariant()].Add(valueName);
        _policyDwords[valueName] = dwordValue;
        _policyKeys[hive.ToLowerInvariant()] = true; // a hive with values necessarily exists
        return this;
    }

    /// <summary>Marks a policy hive as existing (even with no proxy-related values).</summary>
    public InMemoryWinINETProxyStore WithPolicyKeyExists(string hive)
    {
        if (!hive.Equals("machine", StringComparison.OrdinalIgnoreCase) &&
            !hive.Equals("user", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("hive must be 'machine' or 'user'", nameof(hive));
        _policyKeys[hive.ToLowerInvariant()] = true;
        return this;
    }

    private readonly Dictionary<string, bool> _policyKeys = new(StringComparer.Ordinal)
    {
        ["machine"] = false,
        ["user"] = false,
    };

    /// <summary>Reads one managed value as a string (null when absent); test assertion helper.</summary>
    public string? ReadRawString(string valueName)
        => _values.TryGetValue(valueName, out object? v) ? v as string : null;

    /// <summary>Reads one managed value as an int? (null when absent); test assertion helper.</summary>
    public int? ReadRawInt(string valueName)
        => _values.TryGetValue(valueName, out object? v) ? v is int i ? i : null : null;

    /// <summary>True when the named managed value is present at all; test assertion helper.</summary>
    public bool IsValuePresent(string valueName) => _values.ContainsKey(valueName);

    public WinINETProxySnapshot ReadCurrent() => new()
    {
        ProxyEnable = ReadInt(WinINETProxySnapshot.ProxyEnableValueName),
        ProxyEnablePresent = _values.ContainsKey(WinINETProxySnapshot.ProxyEnableValueName),
        ProxyServer = ReadString(WinINETProxySnapshot.ProxyServerValueName),
        ProxyLegacy = ReadString(WinINETProxySnapshot.ProxyLegacyValueName),
        ProxyOverride = ReadString(WinINETProxySnapshot.ProxyOverrideValueName),
        AutoConfigURL = ReadString(WinINETProxySnapshot.AutoConfigURLValueName),
        AutoDetect = ReadInt(WinINETProxySnapshot.AutoDetectValueName),
        AutoDetectPresent = _values.ContainsKey(WinINETProxySnapshot.AutoDetectValueName),
    };

    public OrganizationPolicyState ReadOrganizationPolicy()
    {
        var names = new List<string>();
        bool perMachine = false;
        foreach ((string hive, HashSet<string> set) in _policyValues)
        {
            foreach (string name in set)
            {
                if (!OrganizationPolicyState.ProxyRelatedValueNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                names.Add(name);
                if (name.Equals("ProxySettingsPerUser", StringComparison.OrdinalIgnoreCase)
                    && _policyDwords.TryGetValue(name, out int dword) && dword == 0)
                    perMachine = true;
            }
        }

        return OrganizationPolicyState.FromScan(
            _policyKeys["machine"], _policyKeys["user"], names, perMachine);
    }

    public void ApplyCurrent(WinINETProxySnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (FailNextApply)
        {
            FailNextApply = false;
            throw new UnauthorizedAccessException("injected apply failure");
        }

        WinINETProxySnapshot effective = target;
        if (CorruptProxyServerOnApply is string corrupt)
        {
            CorruptProxyServerOnApply = null; // one-shot: later writes (rollback) stay faithful
            effective = new WinINETProxySnapshot
            {
                ProxyEnable = target.ProxyEnable,
                ProxyEnablePresent = target.ProxyEnablePresent,
                ProxyServer = corrupt,
                ProxyLegacy = target.ProxyLegacy,
                ProxyOverride = target.ProxyOverride,
                AutoConfigURL = target.AutoConfigURL,
                AutoDetect = target.AutoDetect,
                AutoDetectPresent = target.AutoDetectPresent,
            };
        }

        // Same ordering contract as the production store: never enable before the server is set.
        if (effective.ProxyEnable == 1)
        {
            SetString(WinINETProxySnapshot.ProxyServerValueName, effective.ProxyServer);
            SetInt(WinINETProxySnapshot.ProxyEnableValueName, effective.ProxyEnable, effective.ProxyEnablePresent);
        }
        else
        {
            SetInt(WinINETProxySnapshot.ProxyEnableValueName, effective.ProxyEnable, effective.ProxyEnablePresent);
            SetString(WinINETProxySnapshot.ProxyServerValueName, effective.ProxyServer);
        }

        SetString(WinINETProxySnapshot.ProxyLegacyValueName, effective.ProxyLegacy);
        SetString(WinINETProxySnapshot.ProxyOverrideValueName, effective.ProxyOverride);
        SetString(WinINETProxySnapshot.AutoConfigURLValueName, effective.AutoConfigURL);
        SetInt(WinINETProxySnapshot.AutoDetectValueName, effective.AutoDetect, effective.AutoDetectPresent);
    }

    public void NotifySettingsChanged() => NotifyCount++;

    private string? ReadString(string name)
        => _values.TryGetValue(name, out object? v) ? v as string : null;

    private int ReadInt(string name)
        => _values.TryGetValue(name, out object? v) && v is int i ? i : 0;

    private void SetString(string name, string? value)
    {
        if (value is null) _values.Remove(name);
        else _values[name] = value;
    }

    private void SetInt(string name, int value, bool present)
    {
        if (!present) _values.Remove(name);
        else _values[name] = value;
    }
}