using MultiLAN.SystemProxy;
using Xunit;

namespace MultiLAN.SystemProxy.Tests;

/// <summary>
/// VELO-54 conflict detection: the one-click flow must stop (never overwrite) when an
/// existing proxy, PAC script, WPAD auto-detection or organization policy is present, and
/// must allow applying on a clean per-user baseline. A policy KEY existing with no
/// proxy-related values is normal (Windows creates it) and is NOT a conflict.
/// </summary>
public sealed class SystemProxyConflictDetectorTests
{
    private static WinINETProxySnapshot Baseline() => new()
    {
        // The shape a clean Windows 11 user has: ProxyEnable=0 present, ProxyOverride present,
        // ProxyServer / AutoConfigURL / AutoDetect absent.
        ProxyEnable = 0,
        ProxyEnablePresent = true,
        ProxyOverride = "*.local",
        AutoDetectPresent = false,
    };

    private static OrganizationPolicyState NoPolicy() => OrganizationPolicyState.FromScan(false, false, Array.Empty<string>(), false);

    [Fact]
    public void CleanBaseline_NoConflict()
    {
        var conflict = SystemProxyConflictDetector.Detect(Baseline(), NoPolicy());
        Assert.Equal(SystemProxyConflictKind.None, conflict.Kind);
    }

    [Fact]
    public void AllValuesAbsent_NoConflict()
        => Assert.Equal(SystemProxyConflictKind.None,
            SystemProxyConflictDetector.Detect(WinINETProxySnapshot.Empty, NoPolicy()).Kind);

    [Fact]
    public void DisabledProxyServerValue_IsNotAConflict()
    {
        // ProxyEnable=0 with a saved (disabled) proxy server: safe to back up and overwrite.
        WinINETProxySnapshot withServer = new()
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            ProxyServer = "proxy.corp:8080",
            ProxyOverride = "*.local",
            AutoDetectPresent = false,
        };
        Assert.Equal(SystemProxyConflictKind.None,
            SystemProxyConflictDetector.Detect(withServer, NoPolicy()).Kind);
    }

    [Fact]
    public void EnabledProxy_IsConflict_AndDetailIsMasked()
    {
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 1,
            ProxyEnablePresent = true,
            ProxyServer = "user:secret@proxy.corp:8080",
            AutoDetectPresent = false,
        };

        SystemProxyConflict conflict = SystemProxyConflictDetector.Detect(current, NoPolicy());

        Assert.Equal(SystemProxyConflictKind.ExistingProxy, conflict.Kind);
        Assert.Contains("proxy.corp:8080", conflict.Detail);
        Assert.DoesNotContain("secret", conflict.Detail);
        Assert.Contains("***", conflict.Detail);
    }

    [Fact]
    public void PacScript_IsConflict()
    {
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            AutoConfigURL = "http://user:secret@pac.corp/script.pac",
            AutoDetectPresent = false,
        };

        SystemProxyConflict conflict = SystemProxyConflictDetector.Detect(current, NoPolicy());

        Assert.Equal(SystemProxyConflictKind.PacScript, conflict.Kind);
        Assert.DoesNotContain("secret", conflict.Detail);
    }

    [Fact]
    public void EmptyPacUrl_IsNotAConflict()
    {
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            AutoConfigURL = "",
            AutoDetectPresent = false,
        };
        Assert.Equal(SystemProxyConflictKind.None,
            SystemProxyConflictDetector.Detect(current, NoPolicy()).Kind);
    }

    [Fact]
    public void AutoDetectOn_IsConflict()
    {
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            AutoDetect = 1,
            AutoDetectPresent = true,
        };
        Assert.Equal(SystemProxyConflictKind.AutoDetectEnabled,
            SystemProxyConflictDetector.Detect(current, NoPolicy()).Kind);
    }

    [Fact]
    public void AutoDetectZero_IsNotAConflict()
    {
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            AutoDetect = 0,
            AutoDetectPresent = true,
        };
        Assert.Equal(SystemProxyConflictKind.None,
            SystemProxyConflictDetector.Detect(current, NoPolicy()).Kind);
    }

    [Theory]
    [InlineData("ProxyServer")]
    [InlineData("ProxyEnable")]
    [InlineData("Proxy")]
    [InlineData("ProxyOverride")]
    [InlineData("AutoConfigURL")]
    [InlineData("AutoDetect")]
    [InlineData("ProxyUser")]
    [InlineData("ProxyPass")]
    public void ProxyRelatedPolicyValue_IsConflict(string valueName)
    {
        OrganizationPolicyState policy = OrganizationPolicyState.FromScan(
            machineKeyExists: true, userKeyExists: false,
            proxyRelatedValueNames: new[] { valueName }, perMachineProxyForced: false);

        Assert.Equal(SystemProxyConflictKind.OrganizationPolicy,
            SystemProxyConflictDetector.Detect(Baseline(), policy).Kind);
    }

    [Fact]
    public void PolicyKeyWithoutProxyValues_IsNotAConflict()
    {
        // Windows itself creates the policy key with unrelated values (e.g. CallLegacyWCMPolicies).
        OrganizationPolicyState policy = OrganizationPolicyState.FromScan(
            machineKeyExists: true, userKeyExists: true,
            proxyRelatedValueNames: Array.Empty<string>(), perMachineProxyForced: false);

        Assert.True(policy.MachineKeyExists && policy.UserKeyExists);
        Assert.Equal(SystemProxyConflictKind.None,
            SystemProxyConflictDetector.Detect(Baseline(), policy).Kind);
    }

    [Fact]
    public void PerMachineProxyPolicy_IsConflict_WithItsOwnKind()
    {
        OrganizationPolicyState policy = OrganizationPolicyState.FromScan(
            machineKeyExists: true, userKeyExists: false,
            proxyRelatedValueNames: new[] { "ProxySettingsPerUser" }, perMachineProxyForced: true);

        SystemProxyConflict conflict = SystemProxyConflictDetector.Detect(Baseline(), policy);

        Assert.Equal(SystemProxyConflictKind.PerMachineProxyPolicy, conflict.Kind);
        Assert.Contains("ProxySettingsPerUser=0", conflict.Detail);
    }

    [Fact]
    public void PolicyWinsOverExistingProxy_ReportedFirst()
    {
        // Both present: the policy is the reason VELOCIX structurally cannot/should not apply.
        WinINETProxySnapshot current = new()
        {
            ProxyEnable = 1,
            ProxyEnablePresent = true,
            ProxyServer = "proxy.corp:8080",
            AutoDetectPresent = false,
        };
        OrganizationPolicyState policy = OrganizationPolicyState.FromScan(
            machineKeyExists: false, userKeyExists: true,
            proxyRelatedValueNames: new[] { "ProxyEnable" }, perMachineProxyForced: false);

        Assert.Equal(SystemProxyConflictKind.OrganizationPolicy,
            SystemProxyConflictDetector.Detect(current, policy).Kind);
    }
}