using MultiLAN.Core.Balancing;

namespace MultiLAN.Core.Benchmark;

public sealed class BenchmarkOptions
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public int ConnectionCount { get; init; } = 4;
    public int DurationSeconds { get; init; } = 10;
    public LoadBalancingStrategy Strategy { get; init; } = LoadBalancingStrategy.RoundRobin;
    public int BufferSizeBytes { get; init; } = 64 * 1024;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Per-NIC application-level transfer measured during a run.</summary>
public sealed class NicBenchmarkResult
{
    public required string NicName { get; init; }
    public required string LocalAddress { get; init; }
    public required int InterfaceIndex { get; init; }
    public int ConnectionsPlanned { get; init; }
    public int ConnectionsEstablished { get; init; }
    public bool UnicastInterfaceApplied { get; init; }
    public long BytesSent { get; init; }
    public double Seconds { get; init; }
    public double MbitsPerSecond => Seconds > 0 ? BytesSent * 8.0 / 1_000_000.0 / Seconds : 0;
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class BenchmarkResult
{
    public required DateTimeOffset StartedAtUtc { get; init; }
    public required double DurationSeconds { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Strategy { get; init; }

    public required IReadOnlyList<NicBenchmarkResult> PerNic { get; init; }

    public long TotalBytesSent => PerNic.Sum(n => n.BytesSent);
    public double TotalMbitsPerSecond => PerNic.Sum(n => n.MbitsPerSecond);
    public int TotalConnectionsEstablished => PerNic.Sum(n => n.ConnectionsEstablished);

    /// <summary>
    /// Application-level throughput only. NOT verified against NIC counters or packet capture,
    /// which require a Windows host with real NICs. See docs for the real-machine acceptance gate.
    /// </summary>
    public string MeasurementBasis => "application-level bytes written; NIC-counter/pktmon verification pending (Windows)";
}
