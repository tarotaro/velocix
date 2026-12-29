using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Service.Engine;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-162: a link renegotiation that changes only a NIC's speed (same name, address and
/// index) must reach the running engine's speed-dependent distribution through the normal
/// refresh path, without rebuilding the engine — a rebuild closes established connections.
/// Synthetic NICs on loopback: this verifies the assignment of connections, not throughput.
/// </summary>
public sealed class NicLinkSpeedUpdateHostTests : IDisposable
{
    private const long Gbps = 1_000_000_000;
    private const long TwoAndAHalfGbps = 2_500_000_000;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly MutableAdapterSource _source = new();
    private readonly List<ConnectionEngine> _engines = new();

    public NicLinkSpeedUpdateHostTests() => _listener.Start();

    public void Dispose() => _listener.Stop();

    private MultiLANServiceHost CreateHost(
        LoadBalancingStrategy strategy = LoadBalancingStrategy.WeightedByLinkSpeed,
        INicChangeSignal? signal = null)
    {
        string pipeName = $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            var engine = new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
            lock (_engines) _engines.Add(engine);
            return engine;
        };
        return new MultiLANServiceHost(
            new MultiLANServiceOptions
            {
                PipeName = pipeName,
                NicRefreshInterval = TimeSpan.FromHours(1), // tests drive RefreshNow() / the signal
                AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
                Engine = new EngineOptions { Strategy = strategy },
            },
            adapterSource: _source,
            engineFactory: factory,
            pipeFactory: () => TestPipes.CreateServer(pipeName),
            nicChangeSignal: signal);
    }

    /// <summary>Opens connections one by one and returns how many the first-named NIC and the other got.</summary>
    private async Task<(int First, int Second)> OpenAsync(int count, string first = "ether-a", string second = "ether-b")
    {
        var counts = new Dictionary<string, int> { [first] = 0, [second] = 0 };
        for (int i = 0; i < count; i++)
        {
            EngineConnection connection = await _engines[^1].OpenAsync((IPEndPoint)_listener.LocalEndpoint);
            counts[connection.Binding.NicName]++;
        }
        return (counts[first], counts[second]);
    }

    [Fact]
    public async Task SpeedOnlyChange_ReweightsNewConnections_AndKeepsEstablishedOnes()
    {
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();
        EngineConnection established = await _engines[0].OpenAsync((IPEndPoint)_listener.LocalEndpoint);
        using Socket peer = await _listener.AcceptSocketAsync();
        Assert.Equal((6, 7), await OpenAsync(13)); // 7:7 including the connection above

        _source.SetSpeed("ether-b", Gbps);
        host.RefreshNow();

        Assert.Equal((10, 4), await OpenAsync(14)); // 2.5 : 1
        Assert.Single(_engines); // no rebuild...
        Assert.Equal(ConnectionStatus.Established, established.Statistics.Status);
        await established.SendAsync(new byte[] { 42 }); // ...so the old connection still carries data
        var buffer = new byte[1];
        Assert.Equal(1, await peer.ReceiveAsync(buffer).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(42, buffer[0]);

        _source.SetSpeed("ether-b", TwoAndAHalfGbps);
        host.RefreshNow();
        Assert.Equal((7, 7), await OpenAsync(14)); // renegotiated back up
        Assert.Single(_engines);
    }

    [Fact]
    public async Task SpeedOnlyChange_KeepsTheEnabledProxyListening()
    {
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();
        IpcProxyStatusResult before = await host.Proxy.StartAsync(0);
        using var client = new TcpClient();
        await client.ConnectAsync(IPEndPoint.Parse(before.ListenEndPoint!));
        await client.GetStream().WriteAsync(new byte[] { 5, 1, 0 }); // SOCKS5 greeting
        var reply = new byte[2];
        await client.GetStream().ReadExactlyAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        _source.SetSpeed("ether-b", Gbps);
        host.RefreshNow();

        // A restarted listener would have reset its counters and dropped the client.
        IpcProxyStatusResult after = host.Proxy.GetStatus();
        Assert.Equal(IpcProxyState.Running, after.State);
        Assert.Equal(before.ListenEndPoint, after.ListenEndPoint);
        Assert.Equal(1, after.Accepted);
        Assert.Equal(1, after.Active);
        Assert.Equal((10, 4), await OpenAsync(14));
    }

    [Fact]
    public async Task SpeedOnlyChange_ReachesTheAdaptiveBalancer()
    {
        await using MultiLANServiceHost host = CreateHost(LoadBalancingStrategy.Adaptive);
        await host.StartAsync();

        _source.SetSpeed("ether-b", Gbps);
        host.RefreshNow();

        (int a, int b) = await OpenAsync(28);
        Assert.True(a > b, $"the faster NIC must carry more connections, got {a}:{b}");
        Assert.Single(_engines);
    }

    [Fact]
    public async Task SpeedOnlyChange_IsAppliedThroughTheNicChangeSignal()
    {
        var signal = new ManualSignal();
        await using MultiLANServiceHost host = CreateHost(signal: signal);
        await host.StartAsync();

        _source.SetSpeed("ether-b", Gbps);
        signal.Raise();

        // The drain is asynchronous: poll whole 14-slot cycles until the new ratio shows.
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        (int, int) split = default;
        while (split != (10, 4) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            split = await OpenAsync(14);
        }
        Assert.Equal((10, 4), split);
        Assert.Single(_engines);
    }

    [Fact]
    public async Task UnchangedOrReorderedInventory_DoesNotDisturbTheDistribution()
    {
        _source.SetSpeed("ether-b", Gbps);
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();

        int a = 0, b = 0;
        for (int i = 0; i < 14; i++)
        {
            if (i % 2 == 0) _source.ReverseOrder();
            host.RefreshNow();
            (int first, int second) = await OpenAsync(1);
            a += first;
            b += second;
        }

        Assert.Equal((10, 4), (a, b));
        Assert.Single(_engines);
    }

    [Fact]
    public async Task RepeatedSpeedChanges_DoNotStarveTheSlowerNic()
    {
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();

        // One connection per change: restarting the plan each time would always pick the faster NIC.
        int slower = 0;
        for (int i = 0; i < 28; i++)
        {
            _source.SetSpeed("ether-b", Gbps + i % 2);
            host.RefreshNow();
            slower += (await OpenAsync(1)).Second;
        }

        Assert.InRange(slower, 7, 9); // 28 * 1/3.5 = 8
    }

    [Fact]
    public async Task ExcludedNicSpeedChange_ChangesNothing_AndExplicitWifiIsUpdated()
    {
        _source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();

        _source.SetSpeed("Wi-Fi", 10 * Gbps);
        _source.SetSpeed("Tailscale", 10 * Gbps);
        host.RefreshNow();
        Assert.Equal((7, 7), await OpenAsync(14));
        Assert.Single(_engines);

        await host.SelectAsync(new IpcNicSelectParams { NicNames = new[] { "ether-a", "Wi-Fi" }, UserConsent = true });
        Assert.Equal(2, _engines.Count); // the selection itself rebuilds
        _source.SetSpeed("Wi-Fi", Gbps);
        host.RefreshNow();
        Assert.Equal((10, 4), await OpenAsync(14, "ether-a", "Wi-Fi"));
        Assert.Equal(2, _engines.Count);
    }

    [Fact]
    public async Task InitiallyUnknownSpeed_UsesDefaultWeightUntilFirstKnownSample()
    {
        _source.SetSpeed("ether-b", 0);
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();
        Assert.Equal((14, 0), await OpenAsync(14));

        _source.SetSpeed("ether-b", Gbps);
        host.RefreshNow();
        Assert.Equal((10, 4), await OpenAsync(14));
        Assert.Single(_engines);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task UnknownSpeed_KeepsTheLastKnownSpeed_UntilANewOneIsReported(long unknown)
    {
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();

        _source.SetSpeed("ether-b", unknown); // must not drop ether-b to weight 1 bit/s
        host.RefreshNow();
        Assert.Equal((7, 7), await OpenAsync(14));

        _source.SetSpeed("ether-b", Gbps);
        host.RefreshNow();
        Assert.Equal((10, 4), await OpenAsync(14));
        Assert.Single(_engines);
    }

    [Fact]
    public async Task ConcurrentSelectionAndSpeedRefresh_ConvergeOnTheLatestPair()
    {
        _source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        await using MultiLANServiceHost host = CreateHost();
        await host.StartAsync();
        for (int i = 0; i < 300; i++)
        {
            bool wifi = i % 2 == 0;
            long speed = i % 3 == 0 ? Gbps : TwoAndAHalfGbps;
            string other = wifi ? "Wi-Fi" : "ether-b";
            _source.SetSpeed(other, speed);
            var names = wifi ? new[] { "ether-a", "Wi-Fi" } : Array.Empty<string>();
            using var barrier = new Barrier(2);
            await Task.WhenAll(
                Task.Run(() => { barrier.SignalAndWait(); host.RefreshNow(); }),
                Task.Run(async () => { barrier.SignalAndWait(); await host.SelectAsync(new IpcNicSelectParams { NicNames = names, UserConsent = true }); }));
            ConnectionEngine e = _engines[^1];
            var planner = (ConnectionPlanner)typeof(ConnectionEngine).GetField("_planner",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(e)!;
            var plan = planner.Plan(14, LoadBalancingStrategy.WeightedByLinkSpeed);
            Assert.Equal(speed == Gbps ? 4 : 7, plan.Count(n => n.NicName == other));
            Assert.Equal(speed == Gbps ? 10 : 7, plan.Count(n => n.NicName == "ether-a"));
        }
    }

    private sealed class ManualSignal : INicChangeSignal
    {
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
