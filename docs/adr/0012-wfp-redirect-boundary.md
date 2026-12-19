# ADR 0012: WFP TCP redirect boundary and fail-open contract

- Status: Accepted as an implementation boundary
- Date: 2026-12-18 (updated 2026-12-19, VELO-40: redirect lifecycle/retention scaffold; VELO-43: arm-plan / installability foundation; VELO-44: FWPM user-mode arm/teardown integration)
- Issue: VELO-32 (scaffold: VELO-40, foundation: VELO-43, arm integration: VELO-44)

## Decision

Phase 5 begins with a pure policy seam in `MultiLAN.Core.Wfp`. It classifies TCP flows and returns either
`Bypass` or a loopback redirect. The seam does not register WFP filters, change routes, open sockets, or
claim transparent operation. The future kernel callout must use ALE connect/bind redirection and preserve
the original destination in per-flow redirect state; the local proxy consumes that destination rather than
receiving a substituted endpoint.

Only explicitly configured target process paths are eligible. Loopback, the proxy process/endpoint, DNS,
DHCP, ARP, IPv6 neighbor discovery, LAN destinations, and VPN/Tailscale flows bypass. IPv6 bypasses by
default until an IPv6-specific implementation and test gate exists. Non-TCP traffic always bypasses.

The versioned driver/service contract carries only flow identity, endpoints, build/version data, and an
explicit `FailOpen` response. On driver/service absence, timeout, malformed state, or unsupported flow,
the required behavior is ordinary Windows networking (fail open); no route or adapter setting is changed.

## Redirect scaffold: lifecycle, retention, and engine seam (VELO-40)

VELO-40 adds the cross-platform service-side scaffold that connects the policy seam to a future WFP
callout, without registering filters or touching real traffic. All of it is pure logic in
`MultiLAN.Core.Wfp` and is unit-tested on macOS/Linux:

- `WfpRedirectCoordinator` — the single service-side entry point. It classifies a flow with
  `WfpRedirectPolicy`, retains the original destination when redirecting, builds the versioned
  `WfpRedirectRequest` with a unique per-flow `FlowId`, applies the driver's `WfpRedirectResponse`,
  and answers the proxy's original-destination lookup. Every non-redirect path retains nothing.
- `WfpFlowRedirectTable` + `WfpFlowKey` — bounded, TTL-expiring, thread-safe retention of each
  redirected flow's original destination and issued `FlowId`, keyed by the original 5-tuple. This is
  the service-side half of the retention requirement: the proxy consumes the original destination here
  rather than receiving a substituted endpoint. Unknown, expired, or evicted keys resolve to `null`
  (fail open).
- `IWfpRedirectEngine` + `WfpRedirectSession` — the lifecycle seam. The engine abstracts the
  Windows-only arm/disarm (provider/sublayer/ALE connect-redirect callout/filters). The session is a
  Stopped/Active/Faulted/StopFailed state machine. The fail-open guarantee is state-specific, not
  "anything that is not `Active`": `IsFailOpen` is true only for `Stopped` and `Faulted`, where no
  filters are installed. A failed or throwing arm tears the engine down and reaches `Faulted` only when
  that teardown also succeeds. If teardown itself throws, the session reports `StopFailed` (filters may
  remain, `IsFailOpen` false) rather than falsely claiming ordinary routing: `Stop` throws
  `WfpRedirectStopException` so the caller must retry or escalate, and `Dispose` stays non-throwing but
  records `StopFailed` and `LastError`. `Start` is retriable from `Stopped`/`Faulted` but is rejected
  from `StopFailed` with `InvalidOperationException` (re-arming over possibly-live filters is unsafe);
  the caller must `Stop` back to `Stopped` to re-synchronise first.

The fail-open driver contract (`WfpDriverContract`) now also carries the contract version on the
response. The coordinator honours a redirect only when the response **correlates to the request this
flow issued** (its `FlowId` matches the id handed to the driver for that flow) and is accepted,
non-fail-open, and version-matched. An unknown flow, a mismatched `FlowId`, a rejected/fail-open
response, or a wrong contract version is not honoured; a mismatched or unknown id is ignored outright
so a wrong response for one flow can never cancel another flow's live redirect.

All Windows-only WFP code is isolated in the `MultiLAN.Wfp.Windows` project (TFM `net10.0-windows`,
`EnableWindowsTargeting` so it builds on non-Windows CI like `MultiLAN.Desktop`). `MultiLAN.Core` and
its tests take no Windows dependency. `WindowsWfpRedirectEngine` is the clearly-marked gate: it
registers no filters and arms nothing — `Start` fails open (never throws) so the session stays out of
`Active` — and documents the FWPM/ALE arm sequence a real signed-callout implementation must follow.

## Arm-plan and installability foundation (VELO-43)

VELO-43 advances the clearly-marked Windows gate from a constant-string placeholder to a real, statically
validated arm **plan** plus an installability **probe**, still inside `MultiLAN.Wfp.Windows` and still
fail-open. No WFP object is created, no filter is installed, and no traffic is redirected. The deliverable
is *installability and static contract checking only* — not a working callout.

- `WfpObjectIdentity` — the durable identity (provider / sublayer / per-family ALE connect-redirect callout
  GUIDs, names, sublayer weight) a future signed callout registers under and removes. Pure data, no
  P/Invoke.
- `WfpArmPlan` + `WfpArmPlanBuilder` — the **static contract check**. The builder turns a
  `WfpEngineStartContext` into a validated plan: provider/sublayer specs, the single active-family callout,
  and one filter per configured target process (`FWPM_CONDITION_ALE_APP_ID` equal to the image path). It
  rejects every malformed or contradictory request with a short machine-readable reason instead of arming:
  contract-version mismatch, missing redirect options, invalid redirect address, out-of-range port,
  no/blank/over-length target paths, and an IPv6 redirect endpoint without IPv6 explicitly enabled. Only
  the redirect endpoint's own address family is armed — an IPv4 redirect arms only V4 and IPv6 flows
  bypass (default IPv6 bypass),
  exactly matching `WfpRedirectPolicy`. The fine-grained loopback/proxy/DNS/DHCP/ARP/ND/LAN/VPN·Tailscale
  exclusions remain the callout's classify-time responsibility (the policy), not separate filters. It is
  pure and platform-neutral, unit-tested on macOS/Linux and Windows CI.
- `WfpInstallability` + `IWfpEnvironment` — the **installability probe**. It reports whether the environment
  could install a valid plan (Windows, elevated, callout registered) with a machine-readable reason, never
  installing anything and never throwing. The production `WfpEnvironment` reports `IsCalloutRegistered ==
  false` in every build, because no signed `.sys`/callout is produced, signed, or installed by this change
  (G3). The interface is a test seam so every branch is exercised off-Windows.
- `WindowsWfpRedirectEngine` — now runs both steps on `Start`: static contract check, then installability
  probe. A valid plan + installable environment still stops at `wfp-arm-not-implemented` (the real
  `FwpmTransaction…`/`FwpmFilterAdd` arm sequence is the G3 gate, sketched inline), so `Start` never arms,
  never throws for an expected condition, and `WfpRedirectSession` stays out of `Active` (fail open).

Contract tests live in the new `MultiLAN.Wfp.Windows.Tests` project. They exercise only pure logic (plan
build/validation, installability evaluation via an injected fake environment, and the engine's fail-open
behaviour), perform no P/Invoke and no real WFP registration, and so build on non-Windows CI
(`EnableWindowsTargeting`) and run on both the developer host and Windows CI.

## FWPM user-mode arm/teardown integration (VELO-44)

VELO-44 connects the clearly-marked Windows gate from a constant-string placeholder
(`wfp-arm-not-implemented`) to a real FWPM user-mode arm/teardown path. The boundary is unchanged: no
signed callout is shipped, so the production `WfpEnvironment` still reports `IsCalloutRegistered == false`
and the default engine never reaches the arm step on a real host — it fails open at the installability
probe. This change wires the *path*; live registration remains the G3 hardware gate.

- `IWfpFwpmEngine` / `IWfpFwpmSession` — the FWPM session seam. Each method maps 1:1 onto a FWPM
  user-mode call (`FwpmTransactionBegin0`/`Commit0`/`Abort0`, `FwpmProviderAdd0`, `FwpmSubLayerAdd0`,
  `FwpmCalloutAdd0`, `FwpmFilterAdd0`), so the orchestration — transaction, add ordering, rollback on any
  failure, and teardown — lives in managed code and is unit-testable off-Windows with a recording fake.
- `FwpmNativeEngine` / `FwpmNativeSession` + `WfpNativeMethods` — the production P/Invoke implementation,
  the **only** place real WFP calls are declared. It opens a *dynamic* session
  (`FWPM_SESSION_FLAG_DYNAMIC`) so every object it adds is auto-removed when the handle closes or the
  process exits (fail open). `FWPM_CONDITION_ALE_APP_ID` is built from each target image path with
  `FwpmGetAppIdFromFileName0`, referenced in the filter, and freed after the add (the app-ID blob lifetime
  acceptance criterion). All of it is isolated in `MultiLAN.Wfp.Windows`, guarded by
  `[SupportedOSPlatform("windows")]`, and builds on non-Windows CI against reference assemblies.
- `WfpNativeConstantsTests` — a **source-constant SDK cross-check**. It pins the FWPM layer GUIDs
  (`FWPM_LAYER_ALE_CONNECT_REDIRECT_V4`/`V6`), the `FWPM_CONDITION_ALE_APP_ID` GUID, the action/data-type
  constants (`FWP_ACTION_CALLOUT_TERMINATING` etc.), and the 64-bit marshalled struct sizes to their
  documented Windows SDK values, so a mistyped constant or a reordered struct field is caught in CI — the
  fake-based orchestration tests cannot catch a wrong P/Invoke constant. This is a source cross-check, not
  proof of live behaviour (below).
- `WindowsWfpRedirectEngine` — now arms a valid, installable plan inside a **single WFP transaction**:
  provider → sublayer → active-family callout → one filter per target process → commit. Any failure
  aborts the transaction and closes the session so **no partial provider/sublayer/callout/filter set ever
  remains live**. `Start` still never throws for an expected "cannot arm" condition — FWPM errors are
  classified into short, machine-readable fail-open reasons (`wfp-access-denied`, `wfp-object-exists`,
  `wfp-callout-not-found`, `wfp-unsupported-platform`, or `wfp-arm-failed:<op>:0x<code>`) with no payload.
  `Stop` closes the dynamic session handle, is re-entrant, and keeps the handle on a failed close so the
  session reports `StopFailed` and the teardown is retried rather than falsely claimed complete. The same
  holds when the teardown of a *failed arm* fails: the engine retains the session handle (never drops it)
  and appends `;teardown-failed:<reason>`, so the unconfirmed teardown is retriable and is never mistaken
  for fail-open — the arm-time parallel of the `StopFailed` contract.

The existing `WfpRedirectPolicy`, flow-id correlation, loopback/VPN/Tailscale/LAN/DNS/DHCP/ARP/IPv6
exclusions, default IPv6 bypass, and unknown-response rejection contracts are **unchanged** — the callout
still enforces the fine-grained exclusions at classify time; VELO-44 only adds the arm/teardown wiring.

**Verified at source vs. gated to hardware.** Two distinct levels, kept separate:

- *Source-constant SDK cross-check (done here).* The `FWPM_LAYER_*` / `FWPM_CONDITION_ALE_APP_ID` GUID
  values, the action/data-type constants, and the 64-bit struct sizes are pinned to the Windows SDK by
  `WfpNativeConstantsTests` and the managed arm/teardown orchestration is covered by the recording-fake
  tests. These run off-Windows and perform no P/Invoke.
- *Live Windows G3 verification (NOT done here).* The live FWPM behaviour the native layer drives — real
  provider/sublayer/callout/filter registration, transaction rollback, dynamic-session teardown, the
  runtime marshalling against the real layers, ALE redirect state, and real-traffic behaviour — is
  exercised only on real Windows 11 hardware with a signed callout registered (the administrator-approved
  G3 gate below) and is **not performed or verified by this change**. A pinned source constant is not a
  live-tested one: matching the SDK value does not prove the arm succeeds on hardware.

## Security and deployment boundary

The driver side requires a production code-signing certificate and Windows driver signing/attestation as
applicable, with HVCI/Memory Integrity and Secure Boot compatibility tested on supported Windows 11 builds.
The service must validate contract version and driver build identity, and must not log payloads, TLS data,
credentials, or arbitrary process input. WFP registration, driver installation, test signing, HVCI changes,
Secure Boot changes, and real-traffic redirection are explicitly manual, administrator-approved gates and
are not performed by this change.

## Verification plan

Deterministic tests cover target selection, original-destination retention (table lifecycle: register,
single-consume resolve, flow-id peek, TTL expiry, capacity eviction, key normalization, concurrency),
redirect-session lifecycle and fail-open fault handling (including `StopFailed` when teardown throws,
retry to `Stopped`, and `Dispose` recording an unconfirmed teardown), driver-response flow-id
correlation and contract-version gating, loop prevention, exclusions, IPv6 policy, and fail-open
defaults without registering WFP. A later Windows-only gate must
separately prove signed installation, filter lifetime/rollback, ALE redirect state (the real arm sequence
sketched in `WindowsWfpRedirectEngine`), proxy loop prevention, and traffic behavior with the existing
service proxy. Until those gates pass, WFP transparent control remains unimplemented.

Remaining Windows-only gates (NOT performed or verified by VELO-40, VELO-43, or VELO-44 — VELO-44 adds the
managed arm/teardown orchestration and the isolated FWPM user-mode P/Invoke layer, exercised only through a
recording fake off-Windows; it installs no signed callout and performs no live WFP registration or traffic):

1. **(Implemented by VELO-44, verification still open.)** `WindowsWfpRedirectEngine`'s arm step now runs
   against the FWPM user-mode API: it takes the validated `WfpArmPlan` and creates its provider/sublayer/
   ALE connect-redirect callout/filters inside a single WFP transaction on a dynamic session (objects
   auto-remove on service exit), aborting on any failure so no partial filter set remains, and converting
   each `FWPM_CONDITION_ALE_APP_ID` from the image path with `FwpmGetAppIdFromFileName0` (blob lifetime
   managed). The source constants — `FWPM_LAYER_*`/`FWPM_CONDITION_ALE_APP_ID` GUIDs, action/data-type
   constants, and 64-bit struct sizes — are pinned to the Windows SDK by `WfpNativeConstantsTests`. What
   remains gated to real Windows 11 hardware with a signed callout (gate **G3**): proving the live
   registration, transaction rollback, and dynamic-session teardown actually behave as coded at runtime.
   Until then the arm path is latent — the production environment reports no registered callout, so it is
   never reached on a real host.
2. Correlate the proxy's accepted connection back to `WfpFlowKey` from real redirect state, and dial the
   resolved original destination through the existing `DestinationPolicy`/engine path.
3. Prove signed callout **installation and registration** (`IWfpEnvironment.IsCalloutRegistered` becomes
   true only here — gates **G1** code signing, **G2** real install/SCM registration), filter
   lifetime/rollback, HVCI/Secure Boot compatibility, and real-traffic redirect + proxy-loop prevention on
   supported Windows 11 hardware (gate **G3**).
4. Real-hardware download/iperf3 throughput and the long-run **B1–B8** observation gates remain open and
   are not part of this issue's success criteria (docs/BUILD_GUIDE.md, docs/RELEASE_AND_INSTALL.md).
