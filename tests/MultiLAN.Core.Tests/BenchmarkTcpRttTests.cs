using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-256: per-NIC / per-direction RTT aggregation in the multi-NIC benchmark. The real
/// OS sampler is swapped for deterministic fakes (<see cref="ITcpRttSampler"/>), so the
/// aggregation math, the "sample before socket disposal" placement and the fail-open
/// contract are verified without depending on TCP_INFO availability on the host OS.
/// </summary>
public class BenchmarkTcpRttTests
{
    [Fact]
    public async Task Bidirectional_EachDirectionReportsItsOwnRtt()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        // Upload connections dial the sink, download connections the source: keying the fake
        // sampler on the remote endpoint makes each leg's RTT value deterministic.
        var byRemotePort = new Dictionary<int, TimeSpan?>
        {
            [sink.Port] = TimeSpan.FromMilliseconds(15),
            [source.Port] = TimeSpan.FromMilliseconds(40),
        };
        var sampler = new RemotePortRttSampler { ByRemotePort = byRemotePort };
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false),
            new CurrentProcessResourceProbe(), rttSampler: sampler);
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 2, ConnectionCount = 2 };

        var legs = await benchmark.RunBidirectionalAsync(
            [new NicBinding("loopback", IPAddress.Loopback, 0)], options, source.Port)
            .WaitAsync(TimeSpan.FromSeconds(30));

        var upload = legs.Single(l => l.Direction == BenchmarkDirection.Upload);
        var download = legs.Single(l => l.Direction == BenchmarkDirection.Download);
        foreach (var leg in new[] { upload, download })
        {
            var nic = Assert.Single(leg.PerNic);
            Assert.Empty(nic.Errors);
            Assert.True(nic.ConnectionsEstablished >= 1);
            // One sample per established connection, taken while the socket was still open.
            Assert.Equal(nic.ConnectionsEstablished, nic.TcpRttSamples);
        }
        Assert.Equal(upload.TcpRttSamples + download.TcpRttSamples, sampler.Calls);
        // Each direction keeps its own value — upload and download legs never mix.
        Assert.Equal(TimeSpan.FromMilliseconds(15), upload.AverageTcpRtt);
        Assert.Equal(TimeSpan.FromMilliseconds(15), Assert.Single(upload.PerNic).AverageTcpRtt);
        Assert.Equal(TimeSpan.FromMilliseconds(40), download.AverageTcpRtt);
        Assert.Equal(TimeSpan.FromMilliseconds(40), Assert.Single(download.PerNic).AverageTcpRtt);
        Assert.NotEqual(upload.AverageTcpRtt, download.AverageTcpRtt);
        Assert.All(sampler.SocketWasOpen, open => Assert.True(open)); // sampled before disposal
    }

    [Fact]
    public async Task WeightedAverage_WeightsConnectionsAcrossNics_NotNicAveragesEqually()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        // Round robin plans A,B,A,B,A,B; B loses its first two connects, so B contributes at
        // most one sampled connection while A contributes up to three — unequal per-NIC
        // sample counts with different per-NIC values, the weighting case end to end.
        var connector = new RecordingScriptedConnector
        {
            Script = (nic, attempt) => nic.NicName == "B" && attempt <= 2
                ? ScriptedConnector.Refused()
                : null,
        };
        var sampler = new NicKeyedRttSampler(connector)
            .WithValue("A", TimeSpan.FromMilliseconds(10))
            .WithValue("B", TimeSpan.FromMilliseconds(25));
        var benchmark = new MultiNicBenchmark(connector, new CurrentProcessResourceProbe(), rttSampler: sampler);
        // A zero-length send finishes each upload immediately, so every planned connection
        // (or scripted refusal) resolves before the deadline and the counts are exact.
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 30, ConnectionCount = 6, BufferSizeBytes = 0 };

        BenchmarkResult result = await benchmark.RunAsync(new[]
        {
            new NicBinding("A", IPAddress.Loopback, 1),
            new NicBinding("B", IPAddress.Loopback, 2),
        }, options).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { 3, 3 }, result.PerNic.Select(n => n.ConnectionsPlanned));
        Assert.Equal(new[] { 0, 2 }, result.PerNic.Select(n => n.ConnectionsFailed)); // refusals are scripted
        var a = result.PerNic.Single(n => n.NicName == "A");
        var b = result.PerNic.Single(n => n.NicName == "B");
        Assert.Equal(3, a.ConnectionsEstablished);
        Assert.Equal(1, b.ConnectionsEstablished);
        Assert.Equal(3, a.TcpRttSamples);
        Assert.Equal(1, b.TcpRttSamples);
        Assert.Equal(TimeSpan.FromMilliseconds(10), a.AverageTcpRtt);
        Assert.Equal(TimeSpan.FromMilliseconds(25), b.AverageTcpRtt);
        // Connection-weighted: (10ms*3 + 25ms*1)/4 = 13.75ms — NOT the equal-per-NIC 17.5ms.
        Assert.Equal(4, result.TcpRttSamples);
        Assert.Equal(TimeSpan.FromMilliseconds(13.75), result.AverageTcpRtt);
        Assert.NotEqual(TimeSpan.FromMilliseconds(17.5), result.AverageTcpRtt);
    }

    [Theory]
    [InlineData(false)] // unsupported / unknown: the sampler reports null
    [InlineData(true)]  // non-positive readings (0 and negative) are rejected
    public async Task UnmeasurableSamples_NeverBecomeZeroMilliseconds(bool nonPositive)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var sampler = new QueuedRttSampler();
        foreach (TimeSpan? value in nonPositive
            ? new TimeSpan?[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(-1) }
            : new TimeSpan?[] { null, null })
            sampler.Values.Enqueue(value);
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false),
            new CurrentProcessResourceProbe(), rttSampler: sampler);
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 30, ConnectionCount = 2, BufferSizeBytes = 0 };

        BenchmarkResult result = await benchmark.RunAsync(
            [new NicBinding("loopback", IPAddress.Loopback, 0)], options).WaitAsync(TimeSpan.FromSeconds(30));

        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors);
        Assert.Equal(2, nic.ConnectionsEstablished);
        Assert.Equal(2, sampler.Calls); // every connection asked exactly once
        // Unknown or non-positive readings stay "not measured": null average, zero samples —
        // never a written 0 ms.
        Assert.Null(nic.AverageTcpRtt);
        Assert.Equal(0, nic.TcpRttSamples);
        Assert.Null(result.AverageTcpRtt);
        Assert.Equal(0, result.TcpRttSamples);
    }

    [Fact]
    public async Task PartialCoverage_AveragesOnlyTheSampledConnections()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        // Two connections, one measurable and one unknown: the average covers only the
        // sampled connection and the sample count says so (coverage readable against
        // ConnectionsEstablished). The multiset of consumed values is order-independent.
        var sampler = new QueuedRttSampler();
        sampler.Values.Enqueue(TimeSpan.FromMilliseconds(15));
        sampler.Values.Enqueue(null);
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false),
            new CurrentProcessResourceProbe(), rttSampler: sampler);
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 30, ConnectionCount = 2, BufferSizeBytes = 0 };

        BenchmarkResult result = await benchmark.RunAsync(
            [new NicBinding("loopback", IPAddress.Loopback, 0)], options).WaitAsync(TimeSpan.FromSeconds(30));

        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors);
        Assert.Equal(2, sampler.Calls);
        Assert.Equal(2, nic.ConnectionsEstablished);
        Assert.Equal(TimeSpan.FromMilliseconds(15), nic.AverageTcpRtt);
        Assert.Equal(1, nic.TcpRttSamples);
        Assert.Equal(TimeSpan.FromMilliseconds(15), result.AverageTcpRtt);
        Assert.Equal(1, result.TcpRttSamples);
    }

    [Fact]
    public async Task RttSamplerFailure_FailsOpen_WithoutTouchingTheTransfer()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var sampler = new ThrowingRttSampler();
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false),
            new CurrentProcessResourceProbe(), rttSampler: sampler);
        // Real payload here: the point is that the traffic path keeps transferring normally.
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 2, ConnectionCount = 2 };

        BenchmarkResult result = await benchmark.RunAsync(
            [new NicBinding("loopback", IPAddress.Loopback, 0)], options).WaitAsync(TimeSpan.FromSeconds(30));

        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors); // a broken sampler must never surface as a connection error
        Assert.True(nic.ConnectionsEstablished >= 1);
        Assert.Equal(nic.ConnectionsEstablished, sampler.Calls);
        Assert.Null(nic.AverageTcpRtt);
        Assert.Equal(0, nic.TcpRttSamples);
        Assert.True(result.TotalBytesSent > 0); // transfer completed regardless
    }

    [Fact]
    public void WeightedAverage_Model_IsConnectionWeighted()
    {
        static BenchmarkResult Result(params (int Ms, int Samples)[] perNic) => new()
        {
            StartedAtUtc = DateTimeOffset.UtcNow, DurationSeconds = 1, Host = "h", Port = 1,
            Strategy = "RoundRobin",
            PerNic = perNic.Select((p, i) => new NicBenchmarkResult
            {
                NicName = $"nic{i}", LocalAddress = "127.0.0.1", InterfaceIndex = 0,
                // Same invariant the benchmark enforces: no samples means no average, never 0.
                AverageTcpRtt = p.Samples > 0 ? TimeSpan.FromMilliseconds(p.Ms) : null,
                TcpRttSamples = p.Samples,
            }).ToList(),
        };

        // 10ms x3 + 25ms x1 over 4 connections = 13.75ms, not the equal-per-NIC 17.5ms.
        var weighted = Result((10, 3), (25, 1));
        Assert.Equal(4, weighted.TcpRttSamples);
        Assert.Equal(TimeSpan.FromMilliseconds(13.75), weighted.AverageTcpRtt);
        // A NIC without samples contributes neither weight nor a zero.
        Assert.Equal(TimeSpan.FromMilliseconds(25), Result((0, 0), (25, 2)).AverageTcpRtt);
        // Nothing sampled anywhere: null, never 0.
        Assert.Null(Result((0, 0), (0, 0)).AverageTcpRtt);
        Assert.Equal(0, Result((0, 0), (0, 0)).TcpRttSamples);
    }

    /// <summary>
    /// Real loopback connector that records which NIC each established connection used
    /// (by local port) and can script per-NIC connect failures, so a fake RTT sampler can
    /// return per-NIC values deterministically — loopback hides the NIC from the socket
    /// itself.
    /// </summary>
    private sealed class RecordingScriptedConnector : INicBoundConnector
    {
        private readonly NicBoundConnector _loopback = new(applyUnicastInterface: false);
        private readonly ConcurrentDictionary<string, int> _attemptsByNic = new();

        public ConcurrentDictionary<int, string> NicByLocalPort { get; } = new();
        public Func<NicBinding, int, Task<NicBoundConnection>?>? Script { get; set; }

        public async Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            int attempt = _attemptsByNic.AddOrUpdate(binding.NicName, 1, (_, n) => n + 1);
            if (Script?.Invoke(binding, attempt) is { } scripted) return await scripted.ConfigureAwait(false);
            NicBoundConnection conn =
                await _loopback.ConnectAsync(binding, remote, timeout, cancellationToken).ConfigureAwait(false);
            if (conn.LocalEndPoint is IPEndPoint local) NicByLocalPort[local.Port] = binding.NicName;
            return conn;
        }
    }

    /// <summary>Returns a fixed RTT per remote endpoint (upload leg vs download leg).</summary>
    private sealed class RemotePortRttSampler : ITcpRttSampler
    {
        public required Dictionary<int, TimeSpan?> ByRemotePort { get; init; }
        public ConcurrentQueue<bool> SocketWasOpen { get; } = new();
        public int Calls;

        public TimeSpan? TrySample(Socket socket)
        {
            // The RTT sampler is fail-open inside the benchmark, so an assertion here could
            // be swallowed: record instead, and assert in the test body.
            SocketWasOpen.Enqueue(!socket.SafeHandle.IsClosed);
            Interlocked.Increment(ref Calls);
            return socket.RemoteEndPoint is IPEndPoint ep && ByRemotePort.TryGetValue(ep.Port, out var rtt)
                ? rtt
                : null;
        }
    }

    /// <summary>Returns queued values in call order (null = not measurable).</summary>
    private sealed class QueuedRttSampler : ITcpRttSampler
    {
        public ConcurrentQueue<TimeSpan?> Values { get; } = new();
        public int Calls;

        public TimeSpan? TrySample(Socket socket)
        {
            Interlocked.Increment(ref Calls);
            return Values.TryDequeue(out var rtt) ? rtt : null;
        }
    }

    /// <summary>Returns a per-NIC value resolved through the connector's local-port map.</summary>
    private sealed class NicKeyedRttSampler(RecordingScriptedConnector connector) : ITcpRttSampler
    {
        private readonly ConcurrentDictionary<string, TimeSpan?> _byNic = new();
        public int Calls;

        public NicKeyedRttSampler WithValue(string nic, TimeSpan rtt)
        {
            _byNic[nic] = rtt;
            return this;
        }

        public TimeSpan? TrySample(Socket socket)
        {
            Interlocked.Increment(ref Calls);
            if (socket.LocalEndPoint is IPEndPoint local
                && _byNic.TryGetValue(connector.NicByLocalPort.GetValueOrDefault(local.Port, "?"), out var rtt))
                return rtt;
            return null;
        }
    }

    private sealed class ThrowingRttSampler : ITcpRttSampler
    {
        public int Calls;

        public TimeSpan? TrySample(Socket socket)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("sampler exploded");
        }
    }
}