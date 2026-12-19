using MultiLAN.Wfp.Windows;
using Xunit;

namespace MultiLAN.Wfp.Windows.Tests;

public sealed class WfpInstallabilityTests
{
    [Fact]
    public void Evaluate_reports_installable_when_every_precondition_is_met()
    {
        WfpInstallability result = WfpInstallability.Evaluate(FakeWfpEnvironment.Installable);

        Assert.True(result.CanInstall);
        Assert.Equal("installable", result.Reason);
    }

    [Fact]
    public void Evaluate_reports_not_windows_first()
    {
        var env = new FakeWfpEnvironment { IsWindows = false, IsElevated = true, IsCalloutRegistered = true };

        WfpInstallability result = WfpInstallability.Evaluate(env);

        Assert.False(result.CanInstall);
        Assert.Equal("not-windows", result.Reason);
    }

    [Fact]
    public void Evaluate_reports_not_elevated_when_windows_but_unelevated()
    {
        var env = new FakeWfpEnvironment { IsWindows = true, IsElevated = false, IsCalloutRegistered = true };

        WfpInstallability result = WfpInstallability.Evaluate(env);

        Assert.False(result.CanInstall);
        Assert.Equal("not-elevated", result.Reason);
    }

    [Fact]
    public void Evaluate_reports_callout_not_installed_when_windows_and_elevated_but_no_callout()
    {
        var env = new FakeWfpEnvironment { IsWindows = true, IsElevated = true, IsCalloutRegistered = false };

        WfpInstallability result = WfpInstallability.Evaluate(env);

        Assert.False(result.CanInstall);
        Assert.Equal("wfp-callout-not-installed", result.Reason);
    }

    [Fact]
    public void Evaluate_throws_on_null_environment()
    {
        Assert.Throws<ArgumentNullException>(() => WfpInstallability.Evaluate(null!));
    }

    [Fact]
    public void Production_environment_never_reports_callout_registered()
    {
        // No signed callout/driver is shipped or installed by VELO-43 (G3 gate), so the production
        // environment can never claim a registered callout, on any host.
        var env = new WfpEnvironment();

        Assert.False(env.IsCalloutRegistered);
    }
}
