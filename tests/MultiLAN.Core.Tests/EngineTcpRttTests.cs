using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>TCP RTT in the engine statistics (VELO-102), driven by a scripted sampler.</summary>
public sealed class EngineTcpRttTests : IDisposable
{
    private sealed class FakeSampler : ITcpRttSampler
    {
        /// <summary>Called with the socket's 1-based order of first use.</summary>
        public Func<int, TimeSpan?> Rtt { get; set; } = _ => null;
        private readonly List<Socket> _sockets = new();

        public TimeSpan? TrySample(Socket socket)
        {
            int number;
            lock (_sockets)
            {
                if (!_sockets.Contains(socket)) _sockets.Add(socket);
                number = _sockets.IndexOf(socket) + 1;
            }
            return Rtt(number);
        }
    }

    private static readonly NicBinding A = new("NIC-A", IPAddress.Loopback, 0);
    private static readonly NicBinding B = new("NIC-B", IPAddress.Loopback, 0);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly FakeSampler _sampler = new();

    public EngineTcpRttTests() => _listener.Start();
    public void Dispose() => _listener.Stop();

    private IPEndPoint Remote => (IPEndPoint)_listener.LocalEndpoint;

    private ConnectionEngine Engine() => new(new[] { A, B },
        new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin },
        new NicBoundConnector(applyUnicastInterface: false), rttSampler: _sampler);

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public async Task Snapshot_AveragesPerNicAndInTotal_SeparatelyFromConnectLatency()
    {
        _sampler.Rtt = n => Ms(1000 * n); // far above any loopback connect time
        await using ConnectionEngine engine = Engine();
        await engine.OpenAsync(Remote); // NIC-A 1000 ms
        await engine.OpenAsync(Remote); // NIC-B 2000 ms
        await engine.OpenAsync(Remote); // NIC-A 3000 ms

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(Ms(2000), stats.AverageTcpRtt);
        Assert.Equal(3, stats.TcpRttSamples);
        NicStatistics nicA = stats.PerNic.Single(n => n.NicName == "NIC-A");
        Assert.Equal(Ms(2000), nicA.AverageTcpRtt);
        Assert.Equal(2, nicA.TcpRttSamples);
        Assert.Equal(1, stats.PerNic.Single(n => n.NicName == "NIC-B").TcpRttSamples);

        Assert.True(stats.AverageConnectLatency < Ms(1000));
        Assert.Equal(3, stats.ConnectLatencySamples);
    }

    [Fact]
    public async Task Snapshot_UsesTheLatestValue_WithoutInflatingSamples()
    {
        _sampler.Rtt = _ => Ms(10);
        await using ConnectionEngine engine = Engine();
        EngineConnection connection = await engine.OpenAsync(Remote);
        Assert.Equal(Ms(10), connection.Statistics.TcpRtt);

        _sampler.Rtt = _ => Ms(30);
        engine.Snapshot();
        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(Ms(30), stats.AverageTcpRtt);
        Assert.Equal(1, stats.TcpRttSamples);

        _sampler.Rtt = _ => Ms(50);
        connection.Close(); // the final value is read before the socket goes away
        _sampler.Rtt = _ => Ms(999);
        Assert.Equal(Ms(50), engine.Snapshot().AverageTcpRtt);
    }

    [Fact]
    public async Task Snapshot_DuringFinalSample_SeesOneConnectionBeforeAndAfterFold()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using ConnectionEngine engine = Engine();
        _sampler.Rtt = _ => Ms(10);
        EngineConnection connection = await engine.OpenAsync(Remote);
        _sampler.Rtt = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return Ms(40);
        };
        Task closing = Task.Run(connection.Close);
        var history = new EngineStatisticsAccumulator();
        async Task CaptureAsync()
        {
            await engine.DisposeAsync();
            history.Capture(engine.Snapshot());
        }
        Task capture;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            capture = CaptureAsync();
            Assert.False(capture.IsCompleted);
            EngineStatistics live = engine.Snapshot();
            Assert.Equal(1, live.Established);
            Assert.Equal(0, live.Closed);
            Assert.Equal(Ms(10), live.AverageTcpRtt);
        }
        finally { release.Set(); }
        await Task.WhenAll(closing, capture);
        connection.Close();
        await using var next = Engine();
        EngineStatistics final = history.Merge(next.Snapshot());
        Assert.Equal(1, final.TotalConnections);
        Assert.Equal(Ms(40), Assert.Single(final.PerNic).AverageTcpRtt);
        Assert.Equal(1, final.Closed);
        Assert.Equal(0, final.Established);
        Assert.Equal(1, final.TcpRttSamples);
        Assert.Equal(Ms(40), final.AverageTcpRtt);
    }

    [Fact]
    public async Task UnknownRtt_StaysNull_AndIsLeftOutOfTheAverage()
    {
        _sampler.Rtt = n => n == 1 ? null : Ms(40);
        await using ConnectionEngine engine = Engine();
        await engine.OpenAsync(Remote);
        EngineStatistics unknown = engine.Snapshot();
        Assert.Null(unknown.AverageTcpRtt);
        Assert.Equal(0, unknown.TcpRttSamples);
        Assert.NotNull(unknown.AverageConnectLatency); // not used as a stand-in

        await engine.OpenAsync(Remote);
        EngineStatistics mixed = engine.Snapshot();
        Assert.Equal(Ms(40), mixed.AverageTcpRtt);
        Assert.Equal(1, mixed.TcpRttSamples);
    }

    [Fact]
    public async Task LaterFailure_KeepsTheLastMeasuredValue()
    {
        _sampler.Rtt = _ => Ms(10);
        await using ConnectionEngine engine = Engine();
        EngineConnection connection = await engine.OpenAsync(Remote);
        _sampler.Rtt = _ => null;
        engine.Snapshot();
        connection.Close();
        Assert.Equal(Ms(10), engine.Snapshot().AverageTcpRtt);
    }

    [Fact]
    public async Task ThrowingSampler_NeverAffectsTheConnection()
    {
        _sampler.Rtt = _ => throw new InvalidOperationException("boom");
        await using ConnectionEngine engine = Engine();
        EngineConnection connection = await engine.OpenAsync(Remote);
        Assert.Equal(3, await connection.SendAsync(new byte[3]));
        Assert.Null(engine.Snapshot().AverageTcpRtt);
        connection.Close();
        Assert.Equal(ConnectionStatus.Closed, connection.Statistics.Status);
        Assert.Null(connection.Statistics.LastError);
    }

    [Fact]
    public async Task Accumulator_MergesRttAcrossEngines_WeightedBySamples()
    {
        var history = new EngineStatisticsAccumulator();
        _sampler.Rtt = n => Ms(n <= 2 ? 10 : 100);

        ConnectionEngine first = Engine();
        await first.OpenAsync(Remote); // NIC-A 10
        await first.OpenAsync(Remote); // NIC-B 10
        await first.OpenAsync(Remote); // NIC-A 100
        await first.DisposeAsync();
        history.Capture(first.Snapshot());

        await using ConnectionEngine second = Engine();
        await second.OpenAsync(Remote); // NIC-A 100

        EngineStatistics merged = history.Merge(second.Snapshot());
        Assert.Equal(4, merged.TcpRttSamples);
        Assert.Equal(55, merged.AverageTcpRtt!.Value.TotalMilliseconds, 3);
        NicStatistics nicA = merged.PerNic.Single(n => n.NicName == "NIC-A");
        Assert.Equal(3, nicA.TcpRttSamples);
        Assert.Equal(70, nicA.AverageTcpRtt!.Value.TotalMilliseconds, 3);
        NicStatistics carriedOnly = merged.PerNic.Single(n => n.NicName == "NIC-B");
        Assert.Equal(1, carriedOnly.TcpRttSamples);
        Assert.Equal(Ms(10), carriedOnly.AverageTcpRtt);
    }

    [Fact]
    public async Task Accumulator_WithoutRtt_StaysNull()
    {
        var history = new EngineStatisticsAccumulator();
        ConnectionEngine first = Engine();
        await first.OpenAsync(Remote);
        await first.DisposeAsync();
        history.Capture(first.Snapshot());
        await using ConnectionEngine second = Engine();
        await second.OpenAsync(Remote);

        EngineStatistics merged = history.Merge(second.Snapshot());
        Assert.Null(merged.AverageTcpRtt);
        Assert.Equal(0, merged.TcpRttSamples);
        Assert.All(merged.PerNic, n => Assert.Null(n.AverageTcpRtt));
    }

    [Fact]
    public async Task Ipc_RoundTripsMeasuredAndUnknown_AndReadsOlderServices()
    {
        _sampler.Rtt = n => n == 1 ? Ms(12.5) : null;
        await using ConnectionEngine engine = Engine();
        await engine.OpenAsync(Remote);
        await engine.OpenAsync(Remote);

        string json = JsonSerializer.Serialize(engine.Snapshot(), IpcJson.Options);
        EngineStatistics read = JsonSerializer.Deserialize<EngineStatistics>(json, IpcJson.Options)!;
        Assert.Equal(Ms(12.5), read.AverageTcpRtt);
        Assert.Equal(1, read.TcpRttSamples);
        NicStatistics unknown = read.PerNic.Single(n => n.NicName == "NIC-B");
        Assert.Null(unknown.AverageTcpRtt);
        Assert.NotNull(unknown.AverageConnectLatency);

        // A service from before this field simply does not send it.
        const string older = """{"generatedAtUtc":"2026-12-24T00:00:00+00:00","strategy":"LeastConnections","perNic":[],"averageConnectLatency":"00:00:00.0050000","connectLatencySamples":1,"failures":[]}""";
        EngineStatistics old = JsonSerializer.Deserialize<EngineStatistics>(older, IpcJson.Options)!;
        Assert.Null(old.AverageTcpRtt);
        Assert.Equal(0, old.TcpRttSamples);
        Assert.Equal(Ms(5), old.AverageConnectLatency);
    }
}
