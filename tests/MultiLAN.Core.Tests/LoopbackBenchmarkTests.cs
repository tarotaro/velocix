using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Exercises the real socket data path and per-connection accounting over loopback,
/// so transfer/stat mechanics are verified without physical NICs. (Egress-NIC pinning
/// via IP_UNICAST_IF is skipped on loopback and must be verified on Windows hardware.)
/// </summary>
public class LoopbackBenchmarkTests
{
    [Fact]
    public async Task TcpSink_ReceivesBytes_FromNicBoundConnector()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var binding = new NicBinding("loopback", IPAddress.Loopback, 0);
        var connector = new NicBoundConnector(applyUnicastInterface: false);
        var remote = new IPEndPoint(IPAddress.Loopback, sink.Port);

        using NicBoundConnection conn = await connector.ConnectAsync(binding, remote, TimeSpan.FromSeconds(5));
        Assert.True(conn.Socket.Connected);

        var payload = new byte[65536];
        long total = 0;
        for (int i = 0; i < 16; i++)
            total += await conn.Socket.SendAsync(payload, System.Net.Sockets.SocketFlags.None);

        conn.Socket.Shutdown(System.Net.Sockets.SocketShutdown.Both);

        // Allow the sink to drain.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < total && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(total, sink.BytesReceived);
    }

    [Fact]
    public async Task Benchmark_RunsAndReportsPerConnectionTransfer_OverLoopback()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 4,
            DurationSeconds = 1,
            Strategy = LoadBalancingStrategy.RoundRobin,
        };

        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
        BenchmarkResult result = await benchmark.RunAsync(nics, options);

        Assert.Single(result.PerNic);
        Assert.Equal(4, result.PerNic[0].ConnectionsEstablished);
        Assert.True(result.TotalBytesSent > 0, "expected some bytes to be sent over loopback");
        Assert.True(result.TotalMbitsPerSecond > 0);
    }
}
