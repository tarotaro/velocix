namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Lifecycle state of a single NIC-pinned datagram (UDP) flow. Kept independent from
/// <see cref="Engine.ConnectionStatus"/> (TCP) because UDP is connectionless: there is no
/// handshake, so a flow is "Open" as soon as it is bound/connect()-ed, and it has no
/// graceful FIN — a close is purely local socket teardown (docs/adr/0009 decision 3).
/// </summary>
public enum DatagramFlowStatus
{
    /// <summary>Socket bound to the NIC source and connect()-ed to the remote; usable.</summary>
    Open,

    /// <summary>A send/receive operation failed and terminated the flow.</summary>
    Failed,

    /// <summary>Aborted through a caller cancellation token during an operation.</summary>
    Cancelled,

    /// <summary>Closed locally by the caller or by disposal.</summary>
    Closed,
}
