using System.Runtime.Versioning;
using MultiLAN.Core.Wfp;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// Windows WFP implementation of <see cref="IWfpRedirectEngine"/>. It now builds and statically validates
/// the real WFP arm plan and probes whether the redirect could be installed, then <b>fails open</b>: no
/// signed callout is shipped or installed by VELO-43, so it never arms real filters.
/// </summary>
/// <remarks>
/// <para>
/// This is the explicit, unverified Windows gate described in docs/adr/0012. It does NOT open the WFP
/// engine, register a provider/sublayer/callout, add filters, change routes, or redirect any real traffic.
/// Doing so requires a signed kernel/user-mode callout, driver installation, and HVCI/Secure Boot work that
/// are manual, administrator-approved gates (G1/G2/G3) outside this change — and must not be reported as
/// done until a Windows-only verification gate proves signed installation, filter lifetime/rollback, ALE
/// redirect state, proxy loop prevention, and traffic behavior on real hardware.
/// </para>
/// <para>
/// What VELO-43 adds over the earlier constant-string placeholder: <see cref="Start"/> now runs the two
/// deliverables of this issue before failing open —
/// </para>
/// <list type="number">
/// <item><b>Static contract check</b> — <see cref="WfpArmPlanBuilder"/> turns the start context into a
/// validated <see cref="WfpArmPlan"/> (contract version, redirect endpoint, target processes, IPv6 gating,
/// per-process filters). A malformed or contradictory request fails here with a precise reason.</item>
/// <item><b>Installability probe</b> — <see cref="WfpInstallability"/> reports whether the environment
/// could install the plan (Windows, elevated, callout registered). Because no signed callout is installed,
/// this returns <c>wfp-callout-not-installed</c> and the engine fails open.</item>
/// </list>
/// <para>
/// <see cref="Start"/> never throws for an expected condition and never arms, so
/// <see cref="WfpRedirectSession"/> stays out of the Active state and ordinary Windows networking is in
/// effect. The FWPM/ALE arm sequence a real implementation must follow is sketched below so the boundary
/// and ordering stay unambiguous for the follow-up work.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsWfpRedirectEngine : IWfpRedirectEngine
{
    private readonly IWfpEnvironment _environment;

    public WindowsWfpRedirectEngine()
        : this(new WfpEnvironment()) { }

    /// <summary>Test seam: inject a fake environment to exercise every installability branch off-Windows.</summary>
    public WindowsWfpRedirectEngine(IWfpEnvironment environment)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>The plan built by the last <see cref="Start"/> attempt, or null before the first/invalid one.</summary>
    public WfpArmPlan? LastPlan { get; private set; }

    /// <summary>The installability evaluated by the last <see cref="Start"/> attempt that got that far.</summary>
    public WfpInstallability? LastInstallability { get; private set; }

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

        // 2. Installability probe — can this environment install the (valid) plan at all?
        WfpInstallability installability = WfpInstallability.Evaluate(_environment);
        LastInstallability = installability;
        if (!installability.CanInstall)
            return WfpEngineStartResult.Failure(installability.Reason);

        // 3. Even with a valid plan and an installable environment, the actual FWPM arming is the
        //    unimplemented G3 gate — we never install filters here. A real arm sequence would, inside a
        //    single WFP transaction (FwpmTransactionBegin/Commit, aborting on ANY failure so no partial
        //    filter set remains):
        //      1. FwpmEngineOpen (dynamic session so filters auto-remove if the service dies — fail open).
        //      2. FwpmProviderAdd / FwpmSubLayerAdd for LastPlan.Provider / LastPlan.SubLayer.
        //      3. FwpmCalloutAdd for LastPlan.Callout (ALE_CONNECT_REDIRECT_V4/V6) that preserves the
        //         original destination in per-flow redirect state and rewrites to LastPlan.RedirectEndpoint,
        //         running WfpRedirectPolicy in its classifyFn for the loopback/proxy/DNS/DHCP/ARP/ND/LAN/
        //         VPN·Tailscale/IPv6 exclusions.
        //      4. FwpmFilterAdd for each LastPlan.Filters entry (one per target process, AleAppId match).
        //    None of that is done here: this scaffold stays fail-open by design.
        return WfpEngineStartResult.Failure("wfp-arm-not-implemented");
    }

    public void Stop()
    {
        // Nothing is ever armed by this scaffold, so there is nothing to remove. A real implementation
        // closes the WFP engine handle (a dynamic session removes its own filters), making the system
        // return to ordinary routing. Safe to call when never started and safe to call repeatedly.
    }
}
