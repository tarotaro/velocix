namespace MultiLAN.Core.Health;

/// <summary>
/// Diagnostic snapshot of one NIC's health state. Safe to expose over IPC/logging: NIC
/// name, state, a short reason, counters and timestamps only — no credentials, TLS
/// plaintext or payload content.
/// </summary>
public sealed record NicHealthRecord
{
    /// <summary>NIC name (the tracker's per-NIC identity).</summary>
    public required string NicName { get; init; }

    /// <summary>Current lifecycle state.</summary>
    public required NicHealthState State { get; init; }

    /// <summary>Short human-readable reason for the current state; empty when never changed.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>Consecutive connect failures currently accumulated for this NIC.</summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>When the NIC last entered its current state (UTC).</summary>
    public DateTimeOffset LastChangedUtc { get; init; }

    /// <summary>
    /// When a non-selectable NIC (<see cref="NicHealthState.Stopped"/> or
    /// <see cref="NicHealthState.Degraded"/>) may re-enter as
    /// <see cref="NicHealthState.Revalidating"/> (UTC); null for selectable states or when
    /// no cooldown gate applies.
    /// </summary>
    public DateTimeOffset? EarliestProbeUtc { get; init; }

    /// <summary>
    /// Current cooldown escalation step (0 = base <c>RejoinCooldown</c>). Each failed probe
    /// cycle increments it; a successful rejoin resets it. Exposed for diagnostics only.
    /// </summary>
    public int RejoinEscalation { get; init; }
}
