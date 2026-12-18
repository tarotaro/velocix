namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Point-in-time counters for a <see cref="ForwardProxyServer"/>. Byte counts are relay-level
/// application bytes copied in each direction (not NIC-counter bytes) and never include any
/// connection payload content. Per-NIC distribution is read from the injected engine's own
/// <c>Snapshot()</c>; this surface counts the proxy's protocol-level outcomes.
/// </summary>
public sealed class ForwardProxyStatistics
{
    /// <summary>Connections accepted on the listen endpoint since the server started.</summary>
    public required long AcceptedConnections { get; init; }

    /// <summary>Accepted connections whose inbound handshake was malformed or unsupported.</summary>
    public required long RejectedHandshakes { get; init; }

    /// <summary>Accepted connections whose destination was refused by the destination policy.</summary>
    public required long PolicyRefusals { get; init; }

    /// <summary>Accepted connections whose upstream open failed (DNS or all NIC attempts).</summary>
    public required long UpstreamConnectFailures { get; init; }

    /// <summary>Connections for which an upstream tunnel was successfully established.</summary>
    public required long TunnelsEstablished { get; init; }

    /// <summary>Connections currently being relayed.</summary>
    public required int ActiveConnections { get; init; }

    /// <summary>Total bytes copied from the client side to the upstream side.</summary>
    public required long BytesClientToUpstream { get; init; }

    /// <summary>Total bytes copied from the upstream side back to the client side.</summary>
    public required long BytesUpstreamToClient { get; init; }
}
