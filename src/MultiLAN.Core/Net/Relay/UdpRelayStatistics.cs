namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// Point-in-time counters for a <see cref="UdpRelayListener"/>. Byte and datagram counts
/// are relay-level totals copied in each direction; no datagram payload content is ever
/// stored, logged or surfaced (ADR 0009 decision 6). The per-NIC breakdown shows how flows
/// were distributed across the pinned NICs (the Phase 6 flow-distribution evidence).
/// </summary>
public sealed class UdpRelayStatistics
{
    /// <summary>Distinct client flows opened on the listen endpoint since the relay started.</summary>
    public required long FlowsOpened { get; init; }

    /// <summary>New-client datagrams dropped because the concurrent-flow cap was reached (no flow opened).</summary>
    public required long FlowsRejected { get; init; }

    /// <summary>Flows whose upstream NIC-pinned bind failed (the triggering datagram was dropped).</summary>
    public required long UpstreamBindFailures { get; init; }

    /// <summary>Flows currently being relayed.</summary>
    public required int ActiveFlows { get; init; }

    /// <summary>Datagrams copied from clients to the upstream.</summary>
    public required long DatagramsClientToUpstream { get; init; }

    /// <summary>Datagrams copied from the upstream back to clients.</summary>
    public required long DatagramsUpstreamToClient { get; init; }

    /// <summary>Bytes copied from clients to the upstream.</summary>
    public required long BytesClientToUpstream { get; init; }

    /// <summary>Bytes copied from the upstream back to clients.</summary>
    public required long BytesUpstreamToClient { get; init; }

    /// <summary>Per-NIC flow and byte distribution.</summary>
    public required IReadOnlyList<UdpRelayNicStatistics> PerNic { get; init; }
}

/// <summary>Per-NIC slice of a <see cref="UdpRelayStatistics"/> snapshot.</summary>
public sealed class UdpRelayNicStatistics
{
    /// <summary>NIC the flows were pinned to.</summary>
    public required string NicName { get; init; }

    /// <summary>Total flows ever pinned to this NIC.</summary>
    public required long Flows { get; init; }

    /// <summary>Bytes relayed client-to-upstream over this NIC.</summary>
    public required long BytesClientToUpstream { get; init; }

    /// <summary>Bytes relayed upstream-to-client over this NIC.</summary>
    public required long BytesUpstreamToClient { get; init; }
}
