namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Structured per-flow statistics for a NIC-pinned UDP flow. Deliberately defined
/// separately from <see cref="Engine.ConnectionStatistics"/> (TCP) rather than extending
/// it, because UDP is connectionless and has no handshake/half-close semantics
/// (docs/adr/0009 decision 3).
///
/// Records directional datagram counts and byte totals, lifecycle timestamps and the NIC
/// assignment only. <b>No payload is ever referenced</b> — no datagram contents, remote
/// peer payload or keys are stored, logged or surfaced (docs/adr/0009 decision 5; the
/// TCP statistics' payload-free contract).
///
/// Byte and datagram counters use interlocked accumulation so a live snapshot is safe to
/// read while the flow is in use; the remaining fields are written by whichever operation
/// owns the flow and are intended for observability, not transactional reads.
/// </summary>
public sealed class DatagramFlowStatistics
{
    /// <summary>Caller-assigned flow identifier (0 when unset).</summary>
    public int Id { get; init; }

    /// <summary>NIC the flow is pinned to.</summary>
    public required string NicName { get; init; }

    /// <summary>Source IP the socket is bound to.</summary>
    public required string LocalAddress { get; init; }

    /// <summary>Interface index applied via *_UNICAST_IF (0 when none).</summary>
    public required int InterfaceIndex { get; init; }

    /// <summary>Remote endpoint as "address:port".</summary>
    public required string RemoteEndPoint { get; init; }

    /// <summary>True when IP_UNICAST_IF / IPV6_UNICAST_IF was accepted on this socket.</summary>
    public required bool UnicastInterfaceApplied { get; init; }

    /// <summary>When the flow was opened.</summary>
    public DateTimeOffset StartedAtUtc { get; internal set; }

    /// <summary>When the flow reached a terminal state; null while open.</summary>
    public DateTimeOffset? EndedAtUtc { get; internal set; }

    /// <summary>Current lifecycle state.</summary>
    public DatagramFlowStatus Status { get; internal set; } = DatagramFlowStatus.Open;

    /// <summary>Terminal failure/cancellation reason; null while open or after a local close.</summary>
    public string? FailureReason { get; internal set; }

    /// <summary>Datagrams written to the flow.</summary>
    public long DatagramsSent => Interlocked.Read(ref _datagramsSent);
    internal long _datagramsSent;

    /// <summary>Datagrams read from the flow.</summary>
    public long DatagramsReceived => Interlocked.Read(ref _datagramsReceived);
    internal long _datagramsReceived;

    /// <summary>Application bytes written to the flow.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    internal long _bytesSent;

    /// <summary>Application bytes read from the flow.</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    internal long _bytesReceived;
}
