# ADR 0012: WFP TCP redirect boundary and fail-open contract

- Status: Accepted as an implementation boundary
- Date: 2026-12-18
- Issue: VELO-32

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

## Security and deployment boundary

The driver side requires a production code-signing certificate and Windows driver signing/attestation as
applicable, with HVCI/Memory Integrity and Secure Boot compatibility tested on supported Windows 11 builds.
The service must validate contract version and driver build identity, and must not log payloads, TLS data,
credentials, or arbitrary process input. WFP registration, driver installation, test signing, HVCI changes,
Secure Boot changes, and real-traffic redirection are explicitly manual, administrator-approved gates and
are not performed by this change.

## Verification plan

Deterministic tests cover target selection, original-destination retention, loop prevention, exclusions,
IPv6 policy, and fail-open defaults without registering WFP. A later Windows-only gate must separately prove
signed installation, filter lifetime/rollback, ALE redirect state, proxy loop prevention, and traffic behavior
with the existing service proxy. Until those gates pass, WFP transparent control remains unimplemented.
