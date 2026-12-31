using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// Traffic direction a benchmark run measures. <see cref="Upload"/> is the historical
/// default (client sends to a <c>sink</c>); <see cref="Download"/> reads from a
/// <c>source</c> peer (or an iperf3 reverse-mode server) so acceptance can be evaluated
/// in both directions over the same NIC-pinned, multi-NIC distribution harness.
/// </summary>
public enum BenchmarkDirection
{
    /// <summary>Client streams bytes to the remote and counts bytes written.</summary>
    Upload,

    /// <summary>Client reads bytes streamed by the remote and counts bytes received.</summary>
    Download,
}

public sealed class BenchmarkOptions
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public int ConnectionCount { get; init; } = 4;
    public int DurationSeconds { get; init; } = 10;

    /// <summary>
    /// Largest <see cref="DurationSeconds"/> the run deadline can represent: the
    /// <see cref="System.Threading.CancellationTokenSource(TimeSpan, TimeProvider)"/> built from
    /// it caps the delay at uint.MaxValue milliseconds, so the ceiling is
    /// floor(uint.MaxValue / 1000) = 4294967 seconds. A larger value throws
    /// <see cref="ArgumentOutOfRangeException"/> only once the deadline is armed — after planning,
    /// resolution, and buffer allocation — so the CLI and <see cref="MultiNicBenchmark"/> reject
    /// out-of-range values before any preparation work (VELO-290). Zero stays valid
    /// (<see cref="TimeSpan.Zero"/> is settable); negative values throw the same way.
    /// </summary>
    public const int MaxDurationSeconds = 4_294_967;
    public LoadBalancingStrategy Strategy { get; init; } = LoadBalancingStrategy.RoundRobin;
    /// <summary>Link speeds in bits per second by binding. Missing or nonpositive speeds use weight one.</summary>
    public IReadOnlyDictionary<NicBinding, long>? LinkSpeeds { get; init; }
    public int BufferSizeBytes { get; init; } = 64 * 1024;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Direction to measure. Defaults to <see cref="BenchmarkDirection.Upload"/> so the
    /// existing contract is unchanged; <see cref="BenchmarkDirection.Download"/> measures
    /// the receive path.
    /// </summary>
    public BenchmarkDirection Direction { get; init; } = BenchmarkDirection.Upload;
}

/// <summary>Per-NIC application-level transfer measured during a run.</summary>
public sealed class NicBenchmarkResult
{
    public required string NicName { get; init; }
    public required string LocalAddress { get; init; }
    public required int InterfaceIndex { get; init; }
    public int ConnectionsPlanned { get; init; }
    public int ConnectionsEstablished { get; init; }

    /// <summary>
    /// Planned connections that ended in an error, while connecting or after being
    /// established; each counts at most once. A connection stopped by the measurement
    /// deadline is not a failure, so this is not planned minus established. The NIC-level
    /// "no connection established" note in <see cref="Errors"/> is not counted either.
    /// </summary>
    public int ConnectionsFailed { get; init; }

    /// <summary>
    /// True when at least one connection was established on this NIC in this direction and the OS
    /// accepted *_UNICAST_IF on every one of them. This is not evidence of the packets' actual path.
    /// </summary>
    public bool UnicastInterfaceApplied { get; init; }

    /// <summary>Application-level bytes written by this NIC (upload direction).</summary>
    public long BytesSent { get; init; }

    /// <summary>Application-level bytes read by this NIC (download direction).</summary>
    public long BytesReceived { get; init; }

    /// <summary>Sum of final local TCP sender byte counters on observed upload connections.
    /// Null when none were observed. Each individual 32-bit counter can wrap.</summary>
    public long? ObservedRetransmittedBytes { get; init; }

    /// <summary>Number of established upload connections contributing a counter.</summary>
    public int RetransmissionObservations { get; init; }

    /// <summary>
    /// Average of the OS-measured round-trip times (TCP_INFO, VELO-256) over the successfully
    /// sampled connections of this NIC in this direction. Null when none could be sampled
    /// (unsupported OS, or nothing measurable). This is the TCP stack's own estimate for the
    /// established connection — distinct from the connect latency a client times itself.
    /// </summary>
    public TimeSpan? AverageTcpRtt { get; init; }

    /// <summary>
    /// Number of established connections in this direction that contributed an RTT sample to
    /// <see cref="AverageTcpRtt"/>. Compare with <see cref="ConnectionsEstablished"/> for coverage.
    /// </summary>
    public int TcpRttSamples { get; init; }

    /// <summary>Direction this result was measured in.</summary>
    public BenchmarkDirection Direction { get; init; } = BenchmarkDirection.Upload;

    public double Seconds { get; init; }

    /// <summary>Bytes transferred in the measured direction (sent for upload, received for download).</summary>
    public long TransferredBytes => Direction == BenchmarkDirection.Download ? BytesReceived : BytesSent;

    public double? PeakMbitsPerSecond { get; init; }
    public double MbitsPerSecond => Seconds > 0 ? TransferredBytes * 8.0 / 1_000_000.0 / Seconds : 0;
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class BenchmarkResult
{
    public required DateTimeOffset StartedAtUtc { get; init; }
    public required double DurationSeconds { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Strategy { get; init; }

    /// <summary>Direction this run measured. Defaults to upload for backward compatibility.</summary>
    public BenchmarkDirection Direction { get; init; } = BenchmarkDirection.Upload;

    public required IReadOnlyList<NicBenchmarkResult> PerNic { get; init; }

    /// <summary>
    /// CPU/memory of the benchmark process for the whole run (not per NIC); null when the
    /// run was not observed at all.
    /// </summary>
    public ProcessResourceUsage? ProcessUsage { get; init; }

    public long TotalBytesSent => PerNic.Sum(n => n.BytesSent);
    public long TotalBytesReceived => PerNic.Sum(n => n.BytesReceived);

    /// <summary>Sum over observed upload connections. Compare the observation count with
    /// TotalConnectionsEstablished to determine coverage.</summary>
    public long? ObservedRetransmittedBytes => RetransmissionObservations > 0
        ? PerNic.Sum(n => n.ObservedRetransmittedBytes) : null;

    public int RetransmissionObservations => PerNic.Sum(n => n.RetransmissionObservations);

    /// <summary>Total bytes transferred in the measured direction.</summary>
    public long TotalTransferredBytes => PerNic.Sum(n => n.TransferredBytes);

    public double? TotalPeakMbitsPerSecond { get; init; }
    public double TotalMbitsPerSecond => PerNic.Sum(n => n.MbitsPerSecond);
    public int TotalConnectionsEstablished => PerNic.Sum(n => n.ConnectionsEstablished);

    /// <summary>Failed connections in this direction; see <see cref="NicBenchmarkResult.ConnectionsFailed"/>.</summary>
    public int TotalConnectionsFailed => PerNic.Sum(n => n.ConnectionsFailed);

    /// <summary>
    /// Connection-weighted average of the per-NIC RTT averages (VELO-256): every successfully
    /// sampled connection contributes equally, regardless of how connections are distributed
    /// across NICs — not an equal average of the NIC averages. Null when no connection was sampled.
    /// </summary>
    public TimeSpan? AverageTcpRtt
    {
        get
        {
            int samples = TcpRttSamples;
            if (samples == 0) return null;
            double totalTicks = 0;
            foreach (NicBenchmarkResult n in PerNic)
                if (n.AverageTcpRtt is { } rtt) totalTicks += rtt.Ticks * n.TcpRttSamples;
            return TimeSpan.FromTicks((long)(totalTicks / samples));
        }
    }

    /// <summary>Connections behind <see cref="AverageTcpRtt"/>; 0 when it is null. Compare with
    /// <see cref="TotalConnectionsEstablished"/> for coverage.</summary>
    public int TcpRttSamples => PerNic.Sum(n => n.TcpRttSamples);

    /// <summary>
    /// Application-level throughput only. NOT verified against NIC counters or packet capture,
    /// which require a Windows host with real NICs. See docs for the real-machine acceptance gate.
    /// </summary>
    public string MeasurementBasis => Direction == BenchmarkDirection.Download
        ? "application-level bytes read; NIC-counter/pktmon verification pending (Windows)"
        : "application-level bytes written; NIC-counter/pktmon verification pending (Windows)";
}
