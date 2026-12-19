using MultiLAN.Core.Net;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Flow-level NIC distribution seam for the UDP path: each new datagram flow asks for a
/// NIC binding and, when it ends, releases it. This is the datagram counterpart of the
/// TCP engine's per-connection NIC selection (ADR 0002/0003), kept as a standalone
/// component because UDP is a separate lifetime/contract from TCP (ADR 0009 decision 3) —
/// a single flow is pinned to one NIC for its whole life and is never split or migrated.
///
/// Consumers depend on this interface so tests can inject a scripted double (a fixed or
/// predetermined assignment) and verify distribution deterministically without real NIC
/// inventory. The production implementation is <see cref="DatagramFlowNicSelector"/>.
/// </summary>
public interface IDatagramFlowNicSelector
{
    /// <summary>
    /// Chooses the NIC binding a new flow should be pinned to. Always returns a binding
    /// (the selector is constructed with at least one), so the caller never has to handle
    /// a null "no NIC" case here — the fail-safe for an empty NIC set is enforced at
    /// construction time, before any flow is opened.
    /// </summary>
    NicBinding Select();

    /// <summary>
    /// Records that a flow previously assigned to <paramref name="binding"/> has ended, so
    /// load-aware strategies (least-connections) stop counting it. A no-op for stateless
    /// strategies. Releasing a binding that was never selected (or releasing twice) is
    /// tolerated and never drives an active count below zero.
    /// </summary>
    void Release(NicBinding binding);
}
