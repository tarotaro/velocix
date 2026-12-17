namespace MultiLAN.Core.Health;

/// <summary>
/// Explicit lifecycle state of one NIC in the health tracker (VELO-15). State changes
/// never migrate established connections — they only affect which NICs are eligible for
/// <b>new</b> connection selection (docs/adr/0008).
/// </summary>
public enum NicHealthState
{
    /// <summary>
    /// Healthy (or never observed unhealthy): eligible for new connections. This is the
    /// optimistic cold-start state — an unobserved NIC is not penalized, consistent with
    /// the adaptive balancer's optimistic priors and the pre-VELO-15 behaviour.
    /// </summary>
    Available,

    /// <summary>
    /// Connection failures accrued but below the stop threshold. Excluded from normal
    /// new-connection selection, but still participates in the engine's deterministic
    /// all-NICs-unusable fallback (connections are never starved).
    /// Not a terminal state: like <see cref="Stopped"/>, a degraded NIC carries a
    /// rejoin-cooldown gate, and once it elapses the NIC enters <see cref="Revalidating"/>
    /// — a new connection attempt is the revalidation (success returns it to
    /// <see cref="Available"/>, failure stops it with an escalated cooldown). A NIC with
    /// only transient failures therefore probes its way back in instead of being excluded
    /// forever (PR #13 review fix).
    /// </summary>
    Degraded,

    /// <summary>
    /// Confirmed unusable: observed link down, removed from the inventory, or the stop
    /// failure threshold reached. Excluded from new-connection selection. Rejoining
    /// requires the rejoin cooldown to elapse and then a successful probe (connection
    /// attempt) — see <see cref="Revalidating"/>.
    /// </summary>
    Stopped,

    /// <summary>
    /// Rejoin candidate: the cooldown after a <see cref="Stopped"/> period elapsed (or an
    /// address/identifier change invalidated the old binding). Eligible for new connection
    /// attempts that act as the rejoin health check: a success returns it to
    /// <see cref="Available"/>, a failure sends it back to <see cref="Stopped"/> with an
    /// escalated cooldown (flap damping).
    /// </summary>
    Revalidating,
}
