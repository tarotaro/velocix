using System.Runtime.Versioning;
using MultiLAN.Core.Wfp;
using MultiLAN.Wfp.Windows;
using Xunit;

namespace MultiLAN.Wfp.Windows.Tests;

// The engine type is [SupportedOSPlatform("windows")]; its logic here is pure (plan build + installability
// via an injected environment) and makes no P/Invoke, so these tests run on the dev host and Windows CI.
[SupportedOSPlatform("windows")]
public sealed class WindowsWfpRedirectEngineTests
{
    private static WfpEngineStartContext ValidContext(bool enableIpv6 = false, string redirect = "127.0.0.1")
    {
        var options = new WfpRedirectOptions
        {
            RedirectAddress = redirect,
            RedirectPort = 28080,
            TargetProcessPaths = new HashSet<string> { @"C:\Program Files\VELOCIX\app.exe" },
            EnableIpv6 = enableIpv6,
        };
        return new WfpEngineStartContext { RedirectOptions = options };
    }

    [Fact]
    public void Start_fails_closed_on_invalid_plan_without_probing_installability()
    {
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable);
        var badContext = new WfpEngineStartContext
        {
            RedirectOptions = ValidContext().RedirectOptions,
            ContractVersion = WfpDriverContract.Version + 1,
        };

        WfpEngineStartResult result = engine.Start(badContext);

        Assert.False(result.Armed);
        Assert.StartsWith("contract-version-mismatch", result.FailureReason);
        Assert.Null(engine.LastPlan);
        Assert.Null(engine.LastInstallability);
    }

    [Fact]
    public void Start_fails_open_on_missing_redirect_options_without_probing()
    {
        // Runtime input (deserialization/IPC) can bypass `required`: Start must reject the request with a
        // machine-readable reason and never throw, leaving the session fail-open.
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable);

        WfpEngineStartResult result = engine.Start(new WfpEngineStartContext { RedirectOptions = null! });

        Assert.False(result.Armed);
        Assert.Equal("redirect-options-missing", result.FailureReason);
        Assert.Null(engine.LastPlan);
        Assert.Null(engine.LastInstallability);
    }

    [Fact]
    public void Start_fails_open_when_callout_not_installed_but_records_the_valid_plan()
    {
        var env = new FakeWfpEnvironment { IsWindows = true, IsElevated = true, IsCalloutRegistered = false };
        var engine = new WindowsWfpRedirectEngine(env);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-callout-not-installed", result.FailureReason);
        Assert.NotNull(engine.LastPlan);
        Assert.NotNull(engine.LastInstallability);
        Assert.False(engine.LastInstallability!.CanInstall);
    }

    [Fact]
    public void Start_never_arms_even_when_environment_is_fully_installable()
    {
        // The actual FWPM arming is the unimplemented G3 gate: a valid plan + installable environment must
        // still NOT install filters. It stops at the gate with a precise reason instead.
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-arm-not-implemented", result.FailureReason);
        Assert.NotNull(engine.LastPlan);
        Assert.True(engine.LastInstallability!.CanInstall);
    }

    [Fact]
    public void Default_engine_never_arms_on_this_host()
    {
        // The production environment ships no registered callout, so the default engine cannot arm on any
        // host; it reports a known non-arming reason and never throws.
        var engine = new WindowsWfpRedirectEngine();

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Contains(result.FailureReason, new[] { "not-windows", "not-elevated", "wfp-callout-not-installed" });
    }

    [Fact]
    public void Start_throws_only_for_null_context()
    {
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable);
        Assert.Throws<ArgumentNullException>(() => engine.Start(null!));
    }

    [Fact]
    public void Stop_is_safe_when_never_started_and_repeatable()
    {
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable);
        engine.Stop();
        engine.Stop();
    }

    [Fact]
    public void Session_over_the_real_engine_stays_fail_open()
    {
        // End-to-end with the real lifecycle state machine: a never-arming engine leaves the session in a
        // proven fail-open state (no filters installed, ordinary Windows networking).
        using var session = new WfpRedirectSession(new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable));

        WfpEngineStartResult result = session.Start(new WfpEngineStartContext { RedirectOptions = ValidContext().RedirectOptions });

        Assert.False(result.Armed);
        Assert.False(session.IsActive);
        Assert.True(session.IsFailOpen);
        Assert.Equal(WfpRedirectSessionState.Faulted, session.State);
    }
}
