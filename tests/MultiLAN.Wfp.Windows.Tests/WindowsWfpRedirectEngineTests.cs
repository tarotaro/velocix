using System.Runtime.Versioning;
using MultiLAN.Core.Wfp;
using MultiLAN.Wfp.Windows;
using Xunit;

namespace MultiLAN.Wfp.Windows.Tests;

// The engine type is [SupportedOSPlatform("windows")]; its logic here is pure (plan build + installability
// via an injected environment + arm/teardown over an injected FWPM seam) and makes no P/Invoke, so these
// tests run on the dev host and Windows CI.
[SupportedOSPlatform("windows")]
public sealed class WindowsWfpRedirectEngineTests
{
    private const string AppPath = @"C:\Program Files\VELOCIX\app.exe";

    private static WfpEngineStartContext ValidContext(
        bool enableIpv6 = false, string redirect = "127.0.0.1", params string[] targets)
    {
        var paths = targets.Length == 0 ? new[] { AppPath } : targets;
        var options = new WfpRedirectOptions
        {
            RedirectAddress = redirect,
            RedirectPort = 28080,
            TargetProcessPaths = new HashSet<string>(paths),
            EnableIpv6 = enableIpv6,
        };
        return new WfpEngineStartContext { RedirectOptions = options };
    }

    [Fact]
    public void Start_fails_closed_on_invalid_plan_without_probing_or_opening_the_engine()
    {
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);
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
        Assert.Equal(0, fwpm.OpenCount);
        Assert.False(engine.IsArmed);
    }

    [Fact]
    public void Start_fails_open_on_missing_redirect_options_without_opening_the_engine()
    {
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(new WfpEngineStartContext { RedirectOptions = null! });

        Assert.False(result.Armed);
        Assert.Equal("redirect-options-missing", result.FailureReason);
        Assert.Null(engine.LastPlan);
        Assert.Null(engine.LastInstallability);
        Assert.Equal(0, fwpm.OpenCount);
    }

    [Fact]
    public void Start_fails_open_when_callout_not_installed_without_opening_the_engine()
    {
        var env = new FakeWfpEnvironment { IsWindows = true, IsElevated = true, IsCalloutRegistered = false };
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(env, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-callout-not-installed", result.FailureReason);
        Assert.NotNull(engine.LastPlan);
        Assert.False(engine.LastInstallability!.CanInstall);
        Assert.Equal(0, fwpm.OpenCount); // never reaches the arm step
        Assert.False(engine.IsArmed);
    }

    [Fact]
    public void Start_arms_the_plan_as_one_transaction_when_installable()
    {
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.True(result.Armed);
        Assert.True(engine.IsArmed);
        Assert.Equal(1, fwpm.OpenCount);
        // Ordered, inside one transaction, committed, never aborted, session retained (not disposed).
        Assert.Equal(
            new[] { "begin", "provider", "sublayer", "callout", $"filter:{AppPath}", "commit" },
            fwpm.Session.Operations);
        Assert.True(fwpm.Session.Committed);
        Assert.Equal(0, fwpm.Session.DisposeCount);
    }

    [Fact]
    public void Start_arms_one_filter_per_target_process()
    {
        const string second = @"C:\Program Files\VELOCIX\other.exe";
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext(targets: new[] { AppPath, second }));

        Assert.True(result.Armed);
        Assert.Equal(2, fwpm.Session.Operations.Count(o => o.StartsWith("filter:")));
        Assert.Contains($"filter:{AppPath}", fwpm.Session.Operations);
        Assert.Contains($"filter:{second}", fwpm.Session.Operations);
    }

    [Fact]
    public void Start_aborts_the_transaction_and_fails_open_when_a_filter_add_fails()
    {
        var session = new RecordingFwpmSession { ThrowOn = $"filter:{AppPath}" };
        var fwpm = new RecordingFwpmEngine(session);
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.False(engine.IsArmed);
        Assert.NotNull(engine.LastPlan); // the (valid) plan is still recorded
        // No commit, transaction aborted, handle closed: no partial filter/provider set remains.
        Assert.DoesNotContain("commit", session.Operations);
        Assert.Contains("abort", session.Operations);
        Assert.Contains("dispose", session.Operations);
        Assert.False(session.Committed);
    }

    [Fact]
    public void Start_aborts_when_the_callout_add_fails_before_any_filter()
    {
        var session = new RecordingFwpmSession { ThrowOn = "callout" };
        var fwpm = new RecordingFwpmEngine(session);
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.DoesNotContain(session.Operations, o => o.StartsWith("filter:"));
        Assert.DoesNotContain("commit", session.Operations);
        Assert.Contains("abort", session.Operations);
        Assert.Contains("dispose", session.Operations);
    }

    [Fact]
    public void Start_classifies_access_denied_as_a_stable_reason()
    {
        var session = new RecordingFwpmSession { ThrowOn = "provider", ThrowErrorCode = 0x00000005 };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine(session));

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-access-denied", result.FailureReason);
    }

    [Fact]
    public void Start_classifies_object_exists_as_a_stable_reason()
    {
        var session = new RecordingFwpmSession { ThrowOn = "sublayer", ThrowErrorCode = 0x80320009 };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine(session));

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-object-exists", result.FailureReason);
    }

    [Fact]
    public void Start_keeps_the_operation_and_code_for_an_unclassified_fwpm_error()
    {
        var session = new RecordingFwpmSession { ThrowOn = "callout", ThrowErrorCode = 0x80320035 };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine(session));

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-arm-failed:callout:0x80320035", result.FailureReason);
    }

    [Fact]
    public void Start_fails_open_when_the_engine_cannot_be_opened()
    {
        var fwpm = new RecordingFwpmEngine { ThrowOnOpen = new WfpInteropException("FwpmEngineOpen0", 0x00000005) };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Equal("wfp-access-denied", result.FailureReason);
        Assert.False(engine.IsArmed);
    }

    [Fact]
    public void Start_never_throws_for_an_expected_arm_failure()
    {
        var session = new RecordingFwpmSession { ThrowOn = "begin" };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine(session));

        WfpEngineStartResult result = engine.Start(ValidContext()); // must not throw

        Assert.False(result.Armed);
        Assert.StartsWith("wfp-arm-failed:begin", result.FailureReason);
    }

    [Fact]
    public void Start_retains_the_session_for_retry_when_teardown_of_a_failed_arm_fails()
    {
        // Arm fails (a filter add throws) AND the follow-up close fails: the engine must NOT drop the
        // handle or claim fail-open. It retains the session for a retried Stop() and reports the
        // unconfirmed teardown, so a dropped handle can never leak the engine session.
        var session = new RecordingFwpmSession { ThrowOn = $"filter:{AppPath}", DisposeFailures = 1 };
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine(session));

        WfpEngineStartResult result = engine.Start(ValidContext());

        Assert.False(result.Armed);
        Assert.Contains("teardown-failed", result.FailureReason);
        Assert.True(engine.IsArmed);                 // handle retained for retry (not fail-open yet)
        Assert.Equal(1, session.DisposeCount);
        Assert.Contains("abort", session.Operations); // the transaction was still aborted — no partial state
        Assert.DoesNotContain("commit", session.Operations);

        // Retry teardown: the second close succeeds, so it reaches a confirmed fail-open state.
        engine.Stop();
        Assert.False(engine.IsArmed);
        Assert.Equal(2, session.DisposeCount);
    }

    [Fact]
    public void Session_reports_StopFailed_when_teardown_after_a_failed_arm_fails()
    {
        // End-to-end: a failed arm whose teardown also fails must land in StopFailed (teardown unconfirmed,
        // filters may remain), never Faulted/fail-open, and must stay retriable via Stop().
        var fwpm = new RecordingFwpmEngine(
            new RecordingFwpmSession { ThrowOn = $"filter:{AppPath}", ThrowOnDispose = true });
        using var session = new WfpRedirectSession(
            new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm));

        WfpEngineStartResult result = session.Start(
            new WfpEngineStartContext { RedirectOptions = ValidContext().RedirectOptions });

        Assert.False(result.Armed);
        Assert.False(session.IsActive);
        Assert.False(session.IsFailOpen);
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);

        // Still retriable: Stop() surfaces the unconfirmed teardown rather than falsely reporting Stopped.
        Assert.Throws<WfpRedirectStopException>(() => session.Stop());
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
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
        Assert.False(engine.IsArmed);
    }

    [Fact]
    public void Start_throws_only_for_null_context()
    {
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine());
        Assert.Throws<ArgumentNullException>(() => engine.Start(null!));
    }

    [Fact]
    public void Stop_tears_down_the_armed_session_and_is_reentrant()
    {
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);
        Assert.True(engine.Start(ValidContext()).Armed);

        engine.Stop();
        Assert.False(engine.IsArmed);
        Assert.Equal(1, fwpm.Session.DisposeCount);

        engine.Stop(); // reentrant: no second close
        Assert.Equal(1, fwpm.Session.DisposeCount);
    }

    [Fact]
    public void Stop_is_safe_when_never_started_and_repeatable()
    {
        var fwpm = new RecordingFwpmEngine();
        var engine = new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm);
        engine.Stop();
        engine.Stop();
        Assert.Equal(0, fwpm.Session.DisposeCount);
    }

    [Fact]
    public void Session_over_the_arming_engine_reaches_Active_then_stops()
    {
        using var session = new WfpRedirectSession(
            new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, new RecordingFwpmEngine()));

        WfpEngineStartResult result = session.Start(
            new WfpEngineStartContext { RedirectOptions = ValidContext().RedirectOptions });

        Assert.True(result.Armed);
        Assert.True(session.IsActive);
        Assert.Equal(WfpRedirectSessionState.Active, session.State);

        session.Stop();
        Assert.Equal(WfpRedirectSessionState.Stopped, session.State);
        Assert.True(session.IsFailOpen);
    }

    [Fact]
    public void Session_over_a_non_installable_engine_stays_fail_open()
    {
        // No registered callout: the engine never arms, so the session proves a fail-open state.
        var env = new FakeWfpEnvironment { IsWindows = true, IsElevated = true, IsCalloutRegistered = false };
        using var session = new WfpRedirectSession(
            new WindowsWfpRedirectEngine(env, new RecordingFwpmEngine()));

        WfpEngineStartResult result = session.Start(
            new WfpEngineStartContext { RedirectOptions = ValidContext().RedirectOptions });

        Assert.False(result.Armed);
        Assert.False(session.IsActive);
        Assert.True(session.IsFailOpen);
        Assert.Equal(WfpRedirectSessionState.Faulted, session.State);
    }

    [Fact]
    public void Session_reports_StopFailed_when_teardown_of_an_armed_session_throws()
    {
        // Teardown of a live session fails: the session must NOT claim fail open — filters may remain.
        var fwpm = new RecordingFwpmEngine(new RecordingFwpmSession { ThrowOnDispose = true });
        using var session = new WfpRedirectSession(
            new WindowsWfpRedirectEngine(FakeWfpEnvironment.Installable, fwpm));

        Assert.True(session.Start(
            new WfpEngineStartContext { RedirectOptions = ValidContext().RedirectOptions }).Armed);
        Assert.True(session.IsActive);

        Assert.Throws<WfpRedirectStopException>(() => session.Stop());
        Assert.Equal(WfpRedirectSessionState.StopFailed, session.State);
        Assert.False(session.IsFailOpen);
    }
}
