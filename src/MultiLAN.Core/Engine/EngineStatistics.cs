namespace MultiLAN.Core.Engine;

/// <summary>Per-NIC rollup of the connections recorded by a <see cref="ConnectionEngine"/>.</summary>
public sealed class NicStatistics
{
    public required string NicName { get; init; }
    public required string LocalAddress { get; init; }
    public required int InterfaceIndex { get; init; }

    /// <summary>Connections currently open on this NIC.</summary>
    public int ConnectionsEstablished { get; init; }

    public int ConnectionsClosed { get; init; }
    public int ConnectionsFailed { get; init; }
    public int ConnectionsCancelled { get; init; }

    /// <summary>Connect attempts of connections whose effective NIC is this one.</summary>
    public int ConnectAttempts { get; init; }

    public long BytesSent { get; init; }
    public long BytesReceived { get; init; }

    public TimeSpan? AverageConnectLatency { get; init; }
    public TimeSpan? MaxConnectLatency { get; init; }

    /// <summary>
    /// Number of connect-latency samples behind <see cref="AverageConnectLatency"/>
    /// (VELO-60). Exposed so an <see cref="EngineStatisticsAccumulator"/> can merge
    /// averages across engine rebuilds exactly instead of guessing weights. Additive
    /// field: older readers ignore it, and 0 means "no samples / not reported".
    /// </summary>
    public int ConnectLatencySamples { get; init; }

    /// <inheritdoc cref="EngineStatistics.AverageTcpRtt"/>
    public TimeSpan? AverageTcpRtt { get; init; }

    /// <inheritdoc cref="EngineStatistics.TcpRttSamples"/>
    public int TcpRttSamples { get; init; }
}

/// <summary>Aggregate snapshot of every connection a <see cref="ConnectionEngine"/> recorded.</summary>
public sealed class EngineStatistics
{
    public required DateTimeOffset GeneratedAtUtc { get; init; }
    public required string Strategy { get; init; }
    public required IReadOnlyList<NicStatistics> PerNic { get; init; }

    public int TotalConnections { get; init; }
    public int Pending { get; init; }

    /// <summary>Connections currently open (status Established).</summary>
    public int Established { get; init; }

    public int Closed { get; init; }
    public int Failed { get; init; }
    public int Cancelled { get; init; }

    public long TotalBytesSent { get; init; }
    public long TotalBytesReceived { get; init; }

    /// <summary>Average connect latency (connect start to established) across established connections.</summary>
    public TimeSpan? AverageConnectLatency { get; init; }

    public TimeSpan? MaxConnectLatency { get; init; }

    /// <summary>
    /// Number of connect-latency samples behind <see cref="AverageConnectLatency"/>
    /// (VELO-60). Additive field for exact cross-engine average merging
    /// (<see cref="EngineStatisticsAccumulator"/>); 0 means "no samples / not reported".
    /// </summary>
    public int ConnectLatencySamples { get; init; }

    /// <summary>
    /// Average TCP round-trip time as measured by the OS (TCP_INFO, VELO-102), one value per
    /// connection: its latest. Null = not measured or not reported by an older service; it is
    /// never derived from <see cref="AverageConnectLatency"/>.
    /// </summary>
    public TimeSpan? AverageTcpRtt { get; init; }

    /// <summary>Number of connections behind <see cref="AverageTcpRtt"/>; 0 when it is null.</summary>
    public int TcpRttSamples { get; init; }

    /// <summary>Failed/cancelled connections with their reasons, for reporting.</summary>
    public required IReadOnlyList<ConnectionFailureInfo> Failures { get; init; }
}

/// <summary>One failed or cancelled connection in an <see cref="EngineStatistics"/> report.</summary>
public sealed class ConnectionFailureInfo
{
    public required int ConnectionId { get; init; }
    public required string NicName { get; init; }
    public required string Reason { get; init; }
}
