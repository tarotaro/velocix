namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// Point-in-time counters for a <see cref="TcpRelayListener"/>. Byte counts are
/// relay-level application bytes copied in each direction (not NIC-counter bytes), and
/// never include any connection payload content.
/// </summary>
public sealed class TcpRelayStatistics
{
    /// <summary>Connections accepted on the listen endpoint since the relay started.</summary>
    public required long AcceptedConnections { get; init; }

    /// <summary>Accepted connections whose upstream open failed (inbound socket discarded).</summary>
    public required long UpstreamConnectFailures { get; init; }

    /// <summary>Connections currently being relayed.</summary>
    public required int ActiveConnections { get; init; }

    /// <summary>Total bytes copied from the accepted (client) side to the upstream side.</summary>
    public required long BytesClientToUpstream { get; init; }

    /// <summary>Total bytes copied from the upstream side back to the accepted (client) side.</summary>
    public required long BytesUpstreamToClient { get; init; }
}
