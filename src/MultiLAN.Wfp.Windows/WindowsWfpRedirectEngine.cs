using System.Runtime.Versioning;
using MultiLAN.Core.Wfp;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// Windows WFP implementation of <see cref="IWfpRedirectEngine"/>. It builds and statically validates the
/// real WFP arm plan, probes whether the redirect could be installed, and — when both pass — arms the plan
/// against the FWPM user-mode API inside a single WFP transaction on a dynamic session, aborting on any
/// failure so no partial filter set remains. It stays <b>fail-open</b> by construction: every "cannot arm"
/// condition returns a machine-readable failure instead of throwing, and teardown is re-entrant.
/// </summary>
/// <remarks>
/// <para>
/// The boundary from docs/adr/0012 is unchanged: this change wires the arm/teardown <em>path</em> to the
/// FWPM user-mode API (<see cref="FwpmNativeEngine"/>), but ships no signed callout. The production
/// <see cref="WfpEnvironment"/> reports <c>IsCalloutRegistered == false</c> in every build, so the default
/// engine never reaches the arm step on a real host — it fails open at the installability probe. Live FWPM
/// registration, filter lifetime/rollback, ALE redirect state, signed-callout installation (G1/G2), and
/// real-traffic behaviour remain the administrator-approved Windows hardware gate (G3) and are NOT verified
/// by this change.
/// </para>
/// <para>
/// <see cref="Start"/> runs three steps:
/// </para>
/// <list type="number">
/// <item><b>Static contract check</b> — <see cref="WfpArmPlanBuilder"/> turns the start context into a
/// validated <see cref="WfpArmPlan"/>, rejecting a malformed/contradictory request with a precise reason.</item>
/// <item><b>Installability probe</b> — <see cref="WfpInstallability"/> reports whether the environment
/// could install the plan (Windows, elevated, callout registered). If not, the engine fails open.</item>
/// <item><b>Arm transaction</b> — opens a dynamic FWPM session and, inside one WFP transaction, adds the
/// provider, sublayer, active-family callout, and one filter per target process, then commits. Any failure
/// aborts the transaction and closes the session so no partial state remains (fail open).</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsWfpRedirectEngine : IWfpRedirectEngine
{
    private readonly IWfpEnvironment _environment;
    private readonly IWfpFwpmEngine _fwpm;
    private IWfpFwpmSession? _armedSession;

    public WindowsWfpRedirectEngine()
        : this(new WfpEnvironment(), new FwpmNativeEngine()) { }

    /// <summary>Test seam: inject a fake environment to exercise every installability branch off-Windows.</summary>
    public WindowsWfpRedirectEngine(IWfpEnvironment environment)
        : this(environment, new FwpmNativeEngine()) { }

    /// <summary>
    /// Full test seam: inject both the environment and the FWPM engine so the arm transaction, rollback,
    /// teardown, and error classification are unit-testable off-Windows with no P/Invoke.
    /// </summary>
    public WindowsWfpRedirectEngine(IWfpEnvironment environment, IWfpFwpmEngine fwpm)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _fwpm = fwpm ?? throw new ArgumentNullException(nameof(fwpm));
    }

    /// <summary>The plan built by the last <see cref="Start"/> attempt, or null before the first/invalid one.</summary>
    public WfpArmPlan? LastPlan { get; private set; }

    /// <summary>The installability evaluated by the last <see cref="Start"/> attempt that got that far.</summary>
    public WfpInstallability? LastInstallability { get; private set; }

    /// <summary>True only while a committed FWPM session is held (filters installed and the policy is live).</summary>
    public bool IsArmed => _armedSession is not null;

    public WfpEngineStartResult Start(WfpEngineStartContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. Static contract check — reject a malformed/contradictory request before touching WFP.
        LastPlan = null;
        LastInstallability = null;
        WfpArmPlanResult planResult = WfpArmPlanBuilder.Build(context);
        if (!planResult.Succeeded)
            return WfpEngineStartResult.Failure(planResult.FailureReason ?? "arm-plan-invalid");

        LastPlan = planResult.Plan;

        // 2. Installability probe — can this environment install the (valid) plan at all? The production
        //    environment reports no registered callout, so the default engine stops here and fails open.
        WfpInstallability installability = WfpInstallability.Evaluate(_environment);
        LastInstallability = installability;
        if (!installability.CanInstall)
            return WfpEngineStartResult.Failure(installability.Reason);

        // 3. Arm the validated plan against the FWPM user-mode API as one transaction.
        return Arm(planResult.Plan!);
    }

    private WfpEngineStartResult Arm(WfpArmPlan plan)
    {
        IWfpFwpmSession? session = null;
        try
        {
            session = _fwpm.OpenDynamicSession();
            session.BeginTransaction();
            try
            {
                // Order matters: a sublayer references the provider, the callout references the provider,
                // and each filter references the sublayer + callout.
                session.AddProvider(plan.Provider);
                session.AddSubLayer(plan.SubLayer);
                session.AddCallout(plan.Callout);
                foreach (WfpFilterSpec filter in plan.Filters)
                    session.AddFilter(filter);
                session.CommitTransaction();
            }
            catch
            {
                // Roll the whole arm back as one unit: abort discards every staged add, so no partial
                // provider/sublayer/callout/filter set is ever left live.
                SafeAbort(session);
                throw;
            }

            // Committed: hold the dynamic session so its objects stay live, and are auto-removed on close.
            _armedSession = session;
            return WfpEngineStartResult.Success();
        }
        catch (Exception ex)
        {
            // Start never throws for an expected "cannot arm" condition — it tears the failed arm down and
            // returns a reason instead.
            return FailOpenAfterArmFailure(session, WfpArmFailure.Classify(ex));
        }
    }

    // Tears down a just-failed arm. The transaction is already aborted, so closing the dynamic session
    // handle removes anything staged and no partial provider/sublayer/callout/filter set is left live.
    //   - Close succeeds → fail open: the handle is released and the plain arm reason is returned.
    //   - Close fails → the session handle is RETAINED (not nulled) so a later Stop() can retry the
    //     teardown, and the reason carries ";teardown-failed:<reason>". Teardown is unconfirmed, so the
    //     caller must NOT treat it as fail-open — this is the arm-time parallel of the StopFailed contract
    //     (ADR 0012). A dropped handle here would leak the engine session and lose the retry.
    private WfpEngineStartResult FailOpenAfterArmFailure(IWfpFwpmSession? session, string reason)
    {
        if (session is null)
            return WfpEngineStartResult.Failure(reason); // the engine never opened — nothing to tear down

        try
        {
            session.Dispose();
            _armedSession = null;
            return WfpEngineStartResult.Failure(reason);
        }
        catch (Exception closeEx)
        {
            _armedSession = session;
            return WfpEngineStartResult.Failure($"{reason};teardown-failed:{WfpArmFailure.Classify(closeEx)}");
        }
    }

    public void Stop()
    {
        // Re-entrant and fail-open. Closing the dynamic session handle removes its filters. If the close
        // throws, the session is kept set and the exception propagates so the caller treats teardown as
        // unconfirmed (StopFailed) and retries, rather than assuming ordinary routing was restored.
        IWfpFwpmSession? session = _armedSession;
        if (session is null)
            return;

        session.Dispose();
        _armedSession = null;
    }

    private static void SafeAbort(IWfpFwpmSession session)
    {
        try
        {
            session.AbortTransaction();
        }
        catch
        {
            // Best-effort rollback; closing the dynamic session handle still removes any staged object.
        }
    }
}
