namespace MultiLAN.Core.Balancing;

/// <summary>
/// Observability snapshot of one NIC's adaptive state: the smoothed observations the
/// balancer holds and the composite score they produce. Returned by
/// <see cref="AdaptiveNicBalancer.Snapshot"/> for diagnostics and tests. Carries no
/// credentials, payload or endpoint data — only aggregate NIC metrics.
/// </summary>
public sealed class AdaptiveNicScore
{
    public required string NicName { get; init; }

    /// <summary>Composite score in [0, 1] (1 = most preferred) for the snapshot's load assumption.</summary>
    public required double Score { get; init; }

    /// <summary>Static link-speed weight used for capacity scaling (>= 1).</summary>
    public required double LinkSpeedWeight { get; init; }

    /// <summary>Active connections assumed when the score was computed.</summary>
    public required int ActiveConnections { get; init; }

    /// <summary>Smoothed recent throughput in bytes/sec; null until a sample is recorded.</summary>
    public double? SmoothedThroughputBytesPerSecond { get; init; }

    /// <summary>Smoothed connect latency in milliseconds; null until a successful connect.</summary>
    public double? SmoothedConnectLatencyMs { get; init; }

    /// <summary>Smoothed connect-success ratio in [0, 1]; null until a connect result is recorded.</summary>
    public double? SmoothedSuccessRatio { get; init; }

    /// <summary>Total connect results observed (successes + failures).</summary>
    public required int ConnectResults { get; init; }

    /// <summary>False when the NIC is currently judged unhealthy and excluded from normal selection.</summary>
    public required bool Healthy { get; init; }
}
