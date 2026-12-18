# ADR 0012: WFP TCP redirect boundary and fail-open contract

- Status: Accepted as an implementation boundary
- Date: 2026-12-18 (updated 2026-12-19, VELO-40: redirect lifecycle/retention scaffold; VELO-43: arm-plan / installability foundation)
- Issue: VELO-32 (scaffold: VELO-40, foundation: VELO-43)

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

Remaining Windows-only gates (NOT performed or verified by VELO-40 or VELO-43 — VELO-43 adds only the
statically validated arm plan and the installability probe; it still arms nothing):

1. Implement `WindowsWfpRedirectEngine`'s arm step against FWPM user-mode APIs: take the validated
   `WfpArmPlan` and create its provider/sublayer/ALE connect-redirect callout/filters inside a single WFP
   transaction on a dynamic session (filters auto-remove on service exit), aborting on any failure so no
   partial filter set remains (gate **G3**). `FWPM_CONDITION_ALE_APP_ID` is a native app-ID blob, so the
   plan's image-path strings must be converted with `FwpmGetAppIdFromFileName` (or equivalent) and their
   lifetime managed — an acceptance criterion of the arm implementation.
2. Correlate the proxy's accepted connection back to `WfpFlowKey` from real redirect state, and dial the
   resolved original destination through the existing `DestinationPolicy`/engine path.
3. Prove signed callout **installation and registration** (`IWfpEnvironment.IsCalloutRegistered` becomes
   true only here — gates **G1** code signing, **G2** real install/SCM registration), filter
   lifetime/rollback, HVCI/Secure Boot compatibility, and real-traffic redirect + proxy-loop prevention on
   supported Windows 11 hardware (gate **G3**).
4. Real-hardware download/iperf3 throughput and the long-run **B1–B8** observation gates remain open and
   are not part of this issue's success criteria (docs/BUILD_GUIDE.md, docs/RELEASE_AND_INSTALL.md).
