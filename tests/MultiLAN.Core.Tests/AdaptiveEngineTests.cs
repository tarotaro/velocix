using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Integration tests for the <see cref="LoadBalancingStrategy.Adaptive"/> strategy through
/// <see cref="ConnectionEngine"/>: real loopback transfers with per-NIC stats, and
/// deterministic failure injection via <see cref="ScriptedConnector"/> to show that an
/// unhealthy NIC stops receiving new connections while established connections stay pinned.
/// </summary>
public class AdaptiveEngineTests : IDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _remote;

    public AdaptiveEngineTests()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
    }

    public void Dispose() => _listener.Stop();

    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);
    private static readonly NicBinding A = Nic("NIC-A");
    private static readonly NicBinding B = Nic("NIC-B");

    [Fact]
    public async Task Adaptive_OpensEstablishAndPinPerNic()
    {
        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.Adaptive }, connector);

        var opened = new List<EngineConnection>();
        for (int i = 0; i < 6; i++) opened.Add(await engine.OpenAsync(_remote));

        Assert.All(opened, c => Assert.Equal(ConnectionStatus.Established, c.Statistics.Status));
        // Load spreads across both NICs (headroom term penalizes the loaded one).
        Assert.Contains(opened, c => c.Binding.NicName == "NIC-A");
        Assert.Contains(opened, c => c.Binding.NicName == "NIC-B");

        // Established connections keep their NIC: the planned NIC equals the carrying NIC
        // (no mid-stream migration).
        foreach (EngineConnection c in opened)
            Assert.Equal(c.Binding.NicName, c.Statistics.EstablishedNicName);

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(6, stats.Established);
        Assert.Equal("Adaptive", stats.Strategy);

        foreach (EngineConnection c in opened) c.Close();
    }

    [Fact]
    public async Task Adaptive_UnhealthyNicStopsReceivingNewConnections()
    {
        // NIC-A always refuses; NIC-B always establishes. After NIC-A accrues enough
        // failures the adaptive balancer marks it unhealthy and no longer plans it first,
        // so later opens establish on NIC-B in a single attempt (no wasted NIC-A attempt).
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions
            {
                Strategy = LoadBalancingStrategy.Adaptive,
                MaxConnectAttempts = 3,
                Adaptive = new AdaptiveBalancerOptions { MinSamplesForHealth = 3, ExplorationInterval = 0 },
            }, connector);

        var opened = new List<EngineConnection>();
        for (int i = 0; i < 5; i++) opened.Add(await engine.OpenAsync(_remote));

        Assert.All(opened, c => Assert.Equal("NIC-B", c.Binding.NicName)); // all carried by healthy NIC
        Assert.Contains(connector.Calls, c => c.NicName == "NIC-A");       // A was tried early
        // Once A is unhealthy, the final open skips it entirely -> a single attempt on B.
        Assert.Equal(1, opened[^1].Statistics.ConnectAttempts);

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(5, stats.Established);
        Assert.Equal(0, stats.Failed); // every connection ultimately established on NIC-B

        foreach (EngineConnection c in opened) c.Close();
    }

    [Fact]
    public async Task Adaptive_LoopbackTransfer_UpdatesPerNicStats()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000 };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.Adaptive }, connector: null, linkSpeeds: speeds);

        var remote = new IPEndPoint(IPAddress.Loopback, sink.Port);
        IReadOnlyList<EngineConnection> opened = await engine.OpenManyAsync(4, remote);
        Assert.Equal(4, opened.Count);

        var payload = new byte[32 * 1024];
        Random.Shared.NextBytes(payload);
        long totalSent = 0;
        foreach (EngineConnection c in opened)
            totalSent += await c.SendAsync(payload);

        foreach (EngineConnection c in opened) c.Close();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < totalSent && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(totalSent, stats.TotalBytesSent);
        Assert.Equal(totalSent, stats.PerNic.Sum(n => n.BytesSent));
        Assert.Equal(4, stats.Closed);
        Assert.Equal("Adaptive", stats.Strategy);
    }
}
