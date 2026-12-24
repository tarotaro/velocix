namespace MultiLAN.Core.Engine;

/// <summary>
/// Structured per-connection statistics recorded by <see cref="ConnectionEngine"/>:
/// NIC assignment (planned and established), lifecycle timestamps, transferred bytes,
/// failure reasons, connect latency and TCP round-trip time.
///
/// Updated live while a connection is open, so an engine snapshot can report in-flight
/// state. Byte counters use interlocked accumulation; the remaining fields are written
/// by whichever operation owns the connection at that moment and are meant for
/// observability, not transactional reads.
/// </summary>
public sealed class ConnectionStatistics
{
    /// <summary>Engine-assigned sequence number (1-based, monotonic per engine).</summary>
    public required int Id { get; init; }

    /// <summary>NIC of the first connect attempt (the planned assignment).</summary>
    public required string PlannedNicName { get; init; }

    /// <summary>Source IP of the planned NIC.</summary>
    public required string PlannedLocalAddress { get; init; }

    /// <summary>Interface index of the planned NIC.</summary>
    public required int PlannedInterfaceIndex { get; init; }

    /// <summary>Remote endpoint as "address:port".</summary>
    public required string RemoteEndPoint { get; init; }

    /// <summary>When the open sequence started.</summary>
    public DateTimeOffset StartedAtUtc { get; internal set; }

    /// <summary>When the connection reached a terminal state; null while open/pending.</summary>
    public DateTimeOffset? EndedAtUtc { get; internal set; }

    /// <summary>NIC the connection was actually established on (after retries); null until established.</summary>
    public string? EstablishedNicName { get; internal set; }

    /// <summary>Current lifecycle state.</summary>
    public ConnectionStatus Status { get; internal set; }

    /// <summary>Reason of the most recent failed attempt; kept for diagnostics even after a later success.</summary>
    public string? LastError { get; internal set; }

    /// <summary>Terminal failure/cancellation reason; null while open or after a graceful close.</summary>
    public string? FailureReason { get; internal set; }

    /// <summary>Number of connect attempts made (0 until the first attempt starts).</summary>
    public int ConnectAttempts { get; internal set; }

    /// <summary>Connect start to established (successful attempt); null if never established.</summary>
    public TimeSpan? ConnectLatency { get; internal set; }

    /// <summary>
    /// Latest round-trip time the OS measured on this connection (TCP_INFO, VELO-102); null
    /// while unknown. Unlike <see cref="ConnectLatency"/> this is the TCP stack's own value,
    /// excluding connect overhead and proxy handshakes. Behind a forward proxy it is the RTT
    /// to the proxy, the peer of this socket.
    /// </summary>
    public TimeSpan? TcpRtt
    {
        get
        {
            long ticks = Interlocked.Read(ref _tcpRttTicks);
            return ticks > 0 ? new TimeSpan(ticks) : null;
        }
        internal set => Interlocked.Exchange(ref _tcpRttTicks, value?.Ticks ?? 0);
    }
    private long _tcpRttTicks; // 0 = unknown; a single word, so snapshots never read it torn

    /// <summary>True when IP_UNICAST_IF/IPV6_UNICAST_IF was accepted on the established socket.</summary>
    public bool UnicastInterfaceApplied { get; internal set; }

    /// <summary>Application bytes written to this connection.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    internal long _bytesSent;

    /// <summary>Application bytes read from this connection.</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    internal long _bytesReceived;
}
