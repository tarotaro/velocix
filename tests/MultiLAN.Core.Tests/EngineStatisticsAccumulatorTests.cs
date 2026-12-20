using MultiLAN.Core.Engine;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Unit tests for the cross-rebuild statistics carrier (VELO-60, docs/adr/0015): what is
/// carried (cumulative counters, bytes, latency samples, remapped failure details), what
/// is explicitly reset (live gauges), the no-double-count invariant (capture once per
/// engine, pure merge) and the failure-id remapping across generations.
/// </summary>
public class EngineStatisticsAccumulatorTests
{
    private static NicStatistics NicRow(
        string name,
        string address = "10.0.0.5",
        int interfaceIndex = 7,
        int established = 0,
        int closed = 0,
        int failed = 0,
        int cancelled = 0,
        int attempts = 0,
        long bytesSent = 0,
        long bytesReceived = 0,
        TimeSpan? averageLatency = null,
        TimeSpan? maxLatency = null,
        int latencySamples = 0) => new()
        {
            NicName = name,
            LocalAddress = address,
            InterfaceIndex = interfaceIndex,
            ConnectionsEstablished = established,
            ConnectionsClosed = closed,
            ConnectionsFailed = failed,
            ConnectionsCancelled = cancelled,
            ConnectAttempts = attempts,
            BytesSent = bytesSent,
            BytesReceived = bytesReceived,
            AverageConnectLatency = averageLatency,
            MaxConnectLatency = maxLatency,
            ConnectLatencySamples = latencySamples,
        };

    private static EngineStatistics Snapshot(
        IReadOnlyList<NicStatistics>? perNic = null,
        int totalConnections = 0,
        int pending = 0,
        int established = 0,
        int closed = 0,
        int failed = 0,
        int cancelled = 0,
        long bytesSent = 0,
        long bytesReceived = 0,
        TimeSpan? averageLatency = null,
        TimeSpan? maxLatency = null,
        int latencySamples = 0,
        IReadOnlyList<ConnectionFailureInfo>? failures = null) => new()
        {
            GeneratedAtUtc = DateTimeOffset.UnixEpoch,
            Strategy = "LeastConnections",
            PerNic = perNic ?? Array.Empty<NicStatistics>(),
            TotalConnections = totalConnections,
            Pending = pending,
            Established = established,
            Closed = closed,
            Failed = failed,
            Cancelled = cancelled,
            TotalBytesSent = bytesSent,
            TotalBytesReceived = bytesReceived,
            AverageConnectLatency = averageLatency,
            MaxConnectLatency = maxLatency,
            ConnectLatencySamples = latencySamples,
            Failures = failures ?? Array.Empty<ConnectionFailureInfo>(),
        };

    private static ConnectionFailureInfo Failure(int id, string nic = "NIC-A", string reason = "refused") => new()
    {
        ConnectionId = id,
        NicName = nic,
        Reason = reason,
    };

    [Fact]
    public void Merge_WithoutHistory_ReturnsTheCurrentSnapshotUnchanged()
    {
        var accumulator = new EngineStatisticsAccumulator();
        EngineStatistics current = Snapshot(totalConnections: 3, bytesSent: 99);

        Assert.False(accumulator.HasHistory);
        Assert.Same(current, accumulator.Merge(current)); // no history: pass-through, same instance
    }

    [Fact]
    public void Capture_ThenMerge_SumsCumulativeCountersAndBytes()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(
            perNic: new[] { NicRow("NIC-A", closed: 2, failed: 1, attempts: 5, bytesSent: 100, bytesReceived: 40) },
            totalConnections: 3, closed: 2, failed: 1, bytesSent: 100, bytesReceived: 40));

        Assert.True(accumulator.HasHistory);
        EngineStatistics merged = accumulator.Merge(Snapshot(
            perNic: new[] { NicRow("NIC-A", closed: 1, attempts: 2, bytesSent: 10, bytesReceived: 5) },
            totalConnections: 1, closed: 1, bytesSent: 10, bytesReceived: 5));

        Assert.Equal(4, merged.TotalConnections);
        Assert.Equal(3, merged.Closed);
        Assert.Equal(1, merged.Failed);
        Assert.Equal(110, merged.TotalBytesSent);
        Assert.Equal(45, merged.TotalBytesReceived);

        NicStatistics row = Assert.Single(merged.PerNic);
        Assert.Equal("NIC-A", row.NicName);
        Assert.Equal(3, row.ConnectionsClosed);
        Assert.Equal(1, row.ConnectionsFailed);
        Assert.Equal(7, row.ConnectAttempts);
        Assert.Equal(110, row.BytesSent);
        Assert.Equal(45, row.BytesReceived);
    }

    [Fact]
    public void Capture_DoesNotCarryLiveGauges_TheyDescribeTheCurrentEngineOnly()
    {
        var accumulator = new EngineStatisticsAccumulator();
        // A captured engine that still reported open connections (defensive: the session
        // captures after dispose, but the accumulator must not resurrect gauges anyway).
        accumulator.Capture(Snapshot(totalConnections: 5, pending: 2, established: 3));

        EngineStatistics merged = accumulator.Merge(Snapshot(totalConnections: 1, pending: 0, established: 1));

        Assert.Equal(0, merged.Pending);  // current engine's gauge only
        Assert.Equal(1, merged.Established);
        Assert.Equal(6, merged.TotalConnections); // cumulative total still spans both
    }

    [Fact]
    public void Capture_ThenMerge_CarriesHistoryForANicRemovedFromTheBindingSet()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(
            perNic: new[]
            {
                NicRow("NIC-A", address: "10.0.0.5", interfaceIndex: 7, closed: 4, attempts: 4, bytesSent: 500),
                NicRow("NIC-B", address: "10.0.0.6", interfaceIndex: 8, closed: 1, attempts: 1, bytesSent: 70),
            },
            totalConnections: 5, closed: 5, bytesSent: 570));

        // NIC-B is gone from the current engine; NIC-A remains with new activity.
        EngineStatistics merged = accumulator.Merge(Snapshot(
            perNic: new[] { NicRow("NIC-A", address: "10.0.0.5", interfaceIndex: 7, established: 2, closed: 1, attempts: 1, bytesSent: 20) },
            totalConnections: 3, established: 2, closed: 1, bytesSent: 20));

        Assert.Equal(2, merged.PerNic.Count);
        NicStatistics a = merged.PerNic[0]; // current-engine rows keep their position/order
        NicStatistics b = merged.PerNic[1]; // carried-only NIC appended after them

        Assert.Equal("NIC-A", a.NicName);
        Assert.Equal(2, a.ConnectionsEstablished); // live gauge: current engine only
        Assert.Equal(5, a.ConnectionsClosed);
        Assert.Equal(520, a.BytesSent);

        Assert.Equal("NIC-B", b.NicName);
        Assert.Equal(0, b.ConnectionsEstablished); // a removed NIC carries no live connections
        Assert.Equal(1, b.ConnectionsClosed);
        Assert.Equal(70, b.BytesSent);
        Assert.Equal("10.0.0.6", b.LocalAddress); // last known binding identity
        Assert.Equal(8, b.InterfaceIndex);

        Assert.Equal(8, merged.TotalConnections);
        Assert.Equal(590, merged.TotalBytesSent); // 500 (A, gen1) + 70 (B, gen1) + 20 (A, current)
    }

    [Fact]
    public void Capture_ThenMerge_CurrentBindingIdentityWinsForANicInBothGenerations()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(
            perNic: new[] { NicRow("NIC-A", address: "10.0.0.5", interfaceIndex: 7, closed: 1, attempts: 1) },
            totalConnections: 1, closed: 1));

        // The NIC came back with a new address/ifIndex (DHCP change): the current
        // engine's identity wins, the cumulative counters still add up.
        EngineStatistics merged = accumulator.Merge(Snapshot(
            perNic: new[] { NicRow("NIC-A", address: "10.0.0.99", interfaceIndex: 42, closed: 1, attempts: 1) },
            totalConnections: 1, closed: 1));

        NicStatistics row = Assert.Single(merged.PerNic);
        Assert.Equal("10.0.0.99", row.LocalAddress);
        Assert.Equal(42, row.InterfaceIndex);
        Assert.Equal(2, row.ConnectionsClosed);
    }

    [Fact]
    public void Capture_RemapsFailureIdsIntoASessionWideSpace()
    {
        var accumulator = new EngineStatisticsAccumulator();

        // Generation 1: connections 1..3 (id 2 failed). Generation 2 also numbers from 1.
        accumulator.Capture(Snapshot(
            totalConnections: 3, failed: 1,
            failures: new[] { Failure(2, "NIC-A", "refused") }));

        EngineStatistics merged = accumulator.Merge(Snapshot(
            totalConnections: 2, failed: 1,
            failures: new[] { Failure(1, "NIC-B", "timeout") }));

        // Carried: id 2 (offset 0). Current: id 1 shifted past the carried total (3) -> 4.
        Assert.Equal(2, merged.Failures.Count);
        Assert.Equal(2, merged.Failures[0].ConnectionId);
        Assert.Equal("NIC-A", merged.Failures[0].NicName);
        Assert.Equal(4, merged.Failures[1].ConnectionId);
        Assert.Equal("NIC-B", merged.Failures[1].NicName);
        Assert.NotEqual(merged.Failures[0].ConnectionId, merged.Failures[1].ConnectionId);
    }

   [Fact]
    public void Capture_ThirdGeneration_IdsStayUniqueAcrossAllEngines()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(totalConnections: 2, failed: 1, failures: new[] { Failure(2) }));
        // gen1 consumed ids 1..2 (failure id 2 -> session 2); gen2's ids 1..4 map to
        // session 3..6, so its failures (local 1 and 3) become session 3 and 5.
        accumulator.Capture(Snapshot(totalConnections: 4, failed: 2,
            failures: new[] { Failure(1), Failure(3) }));

        EngineStatistics merged = accumulator.Merge(Snapshot(totalConnections: 1, failed: 1,
            failures: new[] { Failure(1) })); // engine-local 1 -> session 7 (past carried total 6)

        int[] ids = merged.Failures.Select(f => f.ConnectionId).ToArray();
        Assert.Equal(new[] { 2, 3, 5, 7 }, ids);
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void Capture_CapsCarriedFailureDetails_KeepingTheMostRecent()
    {
        var accumulator = new EngineStatisticsAccumulator();
        var failures = new List<ConnectionFailureInfo>();
        for (int i = 1; i <= EngineStatisticsAccumulator.MaxCarriedFailures + 100; i++)
            failures.Add(Failure(i));

        accumulator.Capture(Snapshot(totalConnections: failures.Count, failed: failures.Count, failures: failures));
        EngineStatistics merged = accumulator.Merge(Snapshot());

        Assert.Equal(EngineStatisticsAccumulator.MaxCarriedFailures, merged.Failures.Count);
        // The most recent entries survive: ids (TotalConnections - cap + 1) .. TotalConnections.
        int first = failures.Count - EngineStatisticsAccumulator.MaxCarriedFailures + 1;
        Assert.Equal(first, merged.Failures[0].ConnectionId);
        Assert.Equal(failures.Count, merged.Failures[^1].ConnectionId);
    }

    [Fact]
    public void Merge_IsPure_RepeatedSnapshotsNeverAccumulate()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(
            perNic: new[] { NicRow("NIC-A", closed: 2, attempts: 2, bytesSent: 100) },
            totalConnections: 2, closed: 2, bytesSent: 100));

        EngineStatistics current = Snapshot(
            perNic: new[] { NicRow("NIC-A", closed: 1, attempts: 1, bytesSent: 10) },
            totalConnections: 1, closed: 1, bytesSent: 10);

        EngineStatistics first = accumulator.Merge(current);
        EngineStatistics second = accumulator.Merge(current);
        EngineStatistics third = accumulator.Merge(current);

        Assert.Equal(first.TotalConnections, second.TotalConnections);
        Assert.Equal(second.TotalConnections, third.TotalConnections);
        Assert.Equal(first.TotalBytesSent, third.TotalBytesSent);
        Assert.Equal(first.Failures.Count, third.Failures.Count);
        Assert.Equal(3, third.TotalConnections);
        Assert.Equal(110, third.TotalBytesSent);
    }

    [Fact]
    public void Capture_ThenMerge_MergesLatencyCountWeighted_NeverByAveragingAverages()
    {
        var accumulator = new EngineStatisticsAccumulator();
        // Carried: 2 samples averaging 100 ms (sum 200 ms), max 150 ms.
        accumulator.Capture(Snapshot(
            perNic: new[]
            {
                NicRow("NIC-A", averageLatency: TimeSpan.FromMilliseconds(100),
                    maxLatency: TimeSpan.FromMilliseconds(150), latencySamples: 2),
            },
            totalConnections: 2, averageLatency: TimeSpan.FromMilliseconds(100),
            maxLatency: TimeSpan.FromMilliseconds(150), latencySamples: 2));

        // Current: 2 samples averaging 300 ms (sum 600 ms), max 400 ms.
        EngineStatistics merged = accumulator.Merge(Snapshot(
            perNic: new[]
            {
                NicRow("NIC-A", averageLatency: TimeSpan.FromMilliseconds(300),
                    maxLatency: TimeSpan.FromMilliseconds(400), latencySamples: 2),
            },
            totalConnections: 2, averageLatency: TimeSpan.FromMilliseconds(300),
            maxLatency: TimeSpan.FromMilliseconds(400), latencySamples: 2));

        // A naive average-of-averages would also be 200 here; the weights differ below.
        Assert.Equal(4, merged.ConnectLatencySamples);
        Assert.Equal(TimeSpan.FromMilliseconds(200), merged.AverageConnectLatency);
        Assert.Equal(TimeSpan.FromMilliseconds(400), merged.MaxConnectLatency);

        NicStatistics row = Assert.Single(merged.PerNic);
        Assert.Equal(4, row.ConnectLatencySamples);
        Assert.Equal(TimeSpan.FromMilliseconds(200), row.AverageConnectLatency);
        Assert.Equal(TimeSpan.FromMilliseconds(400), row.MaxConnectLatency);
    }

    [Fact]
    public void Capture_ThenMerge_WeightedAverageUsesSampleCounts()
    {
        var accumulator = new EngineStatisticsAccumulator();
        // Carried dominates: 8 samples at 100 ms (sum 800); current: 1 sample at 900 ms.
        accumulator.Capture(Snapshot(
            totalConnections: 8, averageLatency: TimeSpan.FromMilliseconds(100),
            maxLatency: TimeSpan.FromMilliseconds(100), latencySamples: 8));

        EngineStatistics merged = accumulator.Merge(Snapshot(
            totalConnections: 1, averageLatency: TimeSpan.FromMilliseconds(900),
            maxLatency: TimeSpan.FromMilliseconds(900), latencySamples: 1));

        // (800 + 900) / 9 = 188.9 ms — clearly not the midpoint 500 ms.
        Assert.Equal(9, merged.ConnectLatencySamples);
        Assert.NotNull(merged.AverageConnectLatency);
        Assert.True(merged.AverageConnectLatency!.Value.TotalMilliseconds > 188 &&
                    merged.AverageConnectLatency.Value.TotalMilliseconds < 190,
            $"expected ~188.9 ms, got {merged.AverageConnectLatency}");
        Assert.Equal(TimeSpan.FromMilliseconds(900), merged.MaxConnectLatency);
    }

    [Fact]
    public void Capture_WithoutAnyLatency_KeepsAveragesNull()
    {
        var accumulator = new EngineStatisticsAccumulator();
        accumulator.Capture(Snapshot(totalConnections: 1, closed: 1));

        EngineStatistics merged = accumulator.Merge(Snapshot(totalConnections: 1, closed: 1));

        Assert.Equal(0, merged.ConnectLatencySamples);
        Assert.Null(merged.AverageConnectLatency);
        Assert.Null(merged.MaxConnectLatency);
    }

    [Fact]
    public void Capture_RejectsNull_MergeRejectsNull()
    {
        var accumulator = new EngineStatisticsAccumulator();
        Assert.Throws<ArgumentNullException>(() => accumulator.Capture(null!));
        Assert.Throws<ArgumentNullException>(() => accumulator.Merge(null!));
    }
}
