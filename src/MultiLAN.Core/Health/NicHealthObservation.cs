namespace MultiLAN.Core.Health;

/// <summary>
/// One NIC as seen by a periodic inventory refresh: the inputs <see cref="NicHealthTracker"/>
/// uses to detect inventory diffs, link-state changes and address/identifier changes.
/// Produced by the service from its classified adapter list (Core detection/filtering is
/// reused, not re-implemented). Contains only identity and link facts — never credentials,
/// TLS material or payload content.
/// </summary>
public sealed record NicHealthObservation
{
    /// <summary>NIC name — the tracker's per-NIC identity (unique per binding set).</summary>
    public required string NicName { get; init; }

    /// <summary>True when the adapter is currently a usable physical candidate.</summary>
    public required bool IsCandidate { get; init; }

    /// <summary>True when the OS reports the adapter operationally up.</summary>
    public required bool IsLinkUp { get; init; }

    /// <summary>OS-reported link speed in bits/second; -1 when unknown. Informational only.</summary>
    public long LinkSpeedBitsPerSecond { get; init; } = -1;

    /// <summary>First usable IPv4 address as text, or empty when none. Changes force revalidation.</summary>
    public string LocalAddress { get; init; } = string.Empty;

    /// <summary>IPv4 interface index (ifIndex); 0 when unknown. Changes force revalidation.</summary>
    public int InterfaceIndex { get; init; }

    /// <summary>Classification exclusion reason (empty for candidates); surfaced in health records for diagnostics.</summary>
    public string ExclusionReason { get; init; } = string.Empty;
}
