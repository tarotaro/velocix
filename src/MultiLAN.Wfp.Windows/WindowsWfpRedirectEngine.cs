using System.Runtime.Versioning;
using MultiLAN.Core.Wfp;

namespace MultiLAN.Wfp.Windows;

/// <summary>
/// Windows WFP implementation of <see cref="IWfpRedirectEngine"/> — the scaffold's placeholder for the
/// real provider/sublayer/ALE connect-redirect callout and its filters.
/// </summary>
/// <remarks>
/// <para>
/// This is the explicit, unverified Windows gate described in docs/adr/0012. It does NOT yet open the
/// WFP engine, register a provider/sublayer/callout, add filters, change routes, or redirect any real
/// traffic. Doing so requires a signed kernel callout, driver installation, and HVCI/Secure Boot work
/// that are manual, administrator-approved gates outside this change — and must not be reported as done
/// until a Windows-only verification gate proves signed installation, filter lifetime/rollback, ALE
/// redirect state, proxy loop prevention, and traffic behavior on real hardware.
/// </para>
/// <para>
/// Until that implementation lands, <see cref="Start"/> fails open: it returns a failed result (never
/// throws), so <see cref="WfpRedirectSession"/> stays out of the Active state and ordinary Windows
/// networking is in effect. The arm sequence a real implementation must follow is sketched in
/// <see cref="Start"/> so the boundary and ordering are unambiguous for the follow-up work.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsWfpRedirectEngine : IWfpRedirectEngine
{
    private const string NotImplementedReason = "windows-wfp-callout-not-implemented";

    public WfpEngineStartResult Start(WfpEngineStartContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.ContractVersion != WfpDriverContract.Version)
            return WfpEngineStartResult.Failure(
                $"contract-version-mismatch:service={WfpDriverContract.Version},caller={context.ContractVersion}");

        // A real arm sequence (future signed-callout gate) would, inside a single WFP transaction:
        //   1. FwpmEngineOpen (dynamic session so filters auto-remove if the service dies — fail open).
        //   2. FwpmProviderAdd / FwpmSubLayerAdd for the VELOCIX redirect sublayer.
        //   3. FwpmCalloutAdd for the ALE_CONNECT_REDIRECT_V4/V6 callout that preserves the original
        //      destination in per-flow redirect state and rewrites to RedirectOptions' loopback endpoint.
        //   4. FwpmFilterAdd scoped to RedirectOptions.TargetProcessPaths, honouring the policy
        //      exclusions (loopback/proxy/DNS/DHCP/ARP/ND/LAN/VPN·Tailscale, IPv6 off by default).
        //   5. Commit the transaction; on ANY failure, abort it so no partial filter set remains.
        // None of that is done here: this scaffold stays fail-open by design.
        return WfpEngineStartResult.Failure(NotImplementedReason);
    }

    public void Stop()
    {
        // Nothing is ever armed by this scaffold, so there is nothing to remove. A real implementation
        // closes the WFP engine handle (a dynamic session removes its own filters), making the system
        // return to ordinary routing. Safe to call when never started and safe to call repeatedly.
    }
}
