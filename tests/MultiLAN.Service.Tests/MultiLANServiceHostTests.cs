using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Engine;
using Xunit;
using Xunit.Abstractions;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Integration tests for the full Phase 4 path: host lifecycle ⇄ supervised IPC server ⇄
/// the real GUI client (<see cref="IpcServiceConnection"/> over a named pipe), including
/// real engine traffic through <see cref="ConnectionEngine"/> and a loopback TCP sink.
///
/// The tests inject an ACL-free pipe factory on purpose: production ACLs are Windows-only
/// and enforced on real machines (docs/BUILD_GUIDE.md), not in CI. Pipe names are unique
/// per test because xunit runs test classes in parallel.
/// </summary>
public class MultiLANServiceHostTests(ITestOutputHelper output)
{
    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static Func<NamedPipeServerStream> TestPipeFactory(string pipeName)
        => () => TestPipes.CreateServer(pipeName);

    private static MultiLANServiceOptions TestOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        NicRefreshInterval = TimeSpan.FromHours(1), // deterministic: tests drive RefreshNow()
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
    };

    private static IpcServiceConnection CreateClient(string pipeName)
    {
        var options = new IpcServiceConnectionOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(5),
        };
        return new IpcServiceConnection(options, new NamedPipeIpcTransport(options));
    }

    [Fact]
    public async Task Lifecycle_ConnectReadsStatusNicsStatistics_ThenStopsCleanly()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));

        Assert.Equal(IpcServiceState.Stopped, host.State);
        await host.StartAsync();
        Assert.Equal(IpcServiceState.Running, host.State);

        await using var client = CreateClient(pipeName);
        await client.ConnectAsync();

        Assert.Equal(ServiceAvailability.Connected, client.Current.Availability);
        Assert.NotNull(client.Current.Statistics); // engine session exists (2 loopback candidates)

        // Resource counters of this very process, over the real pipe (VELO-103).
        IpcProcessUsage usage = Assert.IsType<IpcProcessUsage>(client.Current.ProcessUsage);
        Assert.Equal(Environment.ProcessId, usage.ProcessId);
        Assert.Equal(Environment.ProcessorCount, usage.ProcessorCount);
        Assert.True(usage.CpuTimeMilliseconds > 0 && usage.WorkingSetBytes > 0);

        // NIC inventory: both Ethernet adapters are candidates, Tailscale is excluded as virtual.
        Assert.NotNull(client.ServiceNicList);
        IpcNicInfo tailscale = Assert.Single(client.ServiceNicList!, n => n.Name == "Tailscale");
        Assert.False(tailscale.IsCandidate);
        Assert.True(tailscale.IsVirtual);
        Assert.NotEmpty(tailscale.ExclusionReason);
        Assert.Equal(2, client.ServiceNicList!.Count(n => n.IsCandidate));

        await host.StopAsync();
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

    [Fact]
    public async Task Start_Twice_Throws_StopWhenStoppedIsIdempotent()
    {
        string pipeName = UniquePipeName();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), pipeFactory: TestPipeFactory(pipeName));

        await host.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        await host.StopAsync();
        await host.StopAsync(); // idempotent
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

  [Fact]
    public async Task Restart_AfterStop_ServesAgainOnAFreshLifetime()
    {
        // The host's state machine allows start-from-Stopped (embedders reuse the
        // instance); the IPC server must not carry a cancelled lifetime token into
        // the second start — otherwise it would report Running while silently
        // listening on nothing.
        string pipeName = UniquePipeName();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), pipeFactory: TestPipeFactory(pipeName));

        await host.StartAsync();
        await host.StopAsync();
        Assert.Equal(IpcServiceState.Stopped, host.State);

        await host.StartAsync();
        Assert.Equal(IpcServiceState.Running, host.State);

        await using var client = CreateClient(pipeName);
        await client.ConnectAsync();
        Assert.Equal(ServiceAvailability.Connected, client.Current.Availability);

        await host.StopAsync();
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

    [Fact]
    public async Task Start_FailingPipeFactory_FailsFastAndReturnsToStopped()
    {
        string pipeName = UniquePipeName();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), pipeFactory: () => throw new UnauthorizedAccessException("ACL denied"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.StartAsync());
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

    [Fact]
    public async Task NicSetChange_RebuildsEngineSession()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName));

        await host.StartAsync();
        lock (engineBindingCounts) Assert.Equal(new[] { 2 }, engineBindingCounts); // ether-a + ether-b

        source.Remove("ether-b");
        host.RefreshNow();
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts);

        await host.StopAsync();
    }

    [Fact]
    public async Task RefreshNow_RenegotiatedSpeedUpdatesNewConnectionsAndKeepsOpenSocket()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        source.AddWireless("Wi-Fi", "Intel Wi-Fi", "127.0.0.1", 0);
        ConnectionEngine? engine = null;
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            engineFactory: (bindings, speeds, _) => engine = new ConnectionEngine(bindings,
                new EngineOptions { Strategy = MultiLAN.Core.Balancing.LoadBalancingStrategy.WeightedByLinkSpeed },
                linkSpeeds: speeds));
        await host.StartAsync();
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var endpoint = new IPEndPoint(IPAddress.Loopback, sink.Port);
        ConnectionEngine original = Assert.IsType<ConnectionEngine>(engine);
        await using var held = await original.OpenAsync(endpoint);

        async Task<int> CountEtherA(int count)
        {
            int onA = 0;
            for (int i = 0; i < count; i++)
            {
                // Automatic selection excludes Wi-Fi. Neither its speed changes nor
                // repeated observations may rewind the wired plan.
                source.SetSpeed("Wi-Fi", 100_000_000 + i / 2);
                host.RefreshNow();
                await using var connection = await original.OpenAsync(endpoint);
                if (connection.Binding.NicName == "ether-a") onA++;
            }
            return onA;
        }

        Assert.Equal(7, await CountEtherA(14));
        source.SetSpeed("ether-b", 1_000_000_000);
        host.RefreshNow();
        Assert.Equal(10, await CountEtherA(14));
        Assert.Same(original, engine);
        Assert.Equal(1, await held.SendAsync(new byte[1]));
    }

    [Fact]
    public async Task DetectionFailure_KeepsServingPreviousInventory()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

        await using var client = CreateClient(pipeName);
        await ConnectUntilInventoryLoadedAsync(client);
        int before = client.ServiceNicList!.Count;

        source.FailNextGetAdapters = true;
        host.RefreshNow(); // enumeration fails: the host must keep the previous inventory
        source.FailNextGetAdapters = false;

        await client.RefreshAsync();
        Assert.Equal(ServiceAvailability.Connected, client.Current.Availability);
        Assert.Equal(before, client.ServiceNicList!.Count);

        await host.StopAsync();
    }

    /// <summary>
    /// Connects the client, retrying while the service-side NIC inventory has not loaded.
    /// ConnectAsync never throws for service-side problems — it maps them onto availability
    /// snapshots — so a transient pipe timeout under CI load would otherwise leave
    /// ServiceNicList null and crash the caller with an NRE that masks the real cause
    /// (main CI run 50338952343, VELO-39). Retrying is what the GUI's polling loop does to
    /// ride out a momentarily unreachable service; if the inventory never loads, the test
    /// fails with the snapshot's detail instead of an NRE.
    /// </summary>
    private static async Task ConnectUntilInventoryLoadedAsync(IpcServiceConnection client, FailureTimeline? timeline = null)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            // VELO-330: ConnectAsync does not throw — failures become availability/error snapshots.
            timeline?.Mark("ipc", $"ConnectUntilInventoryLoadedAsync attempt {attempt}/{maxAttempts}: begin");
            timeline?.ThreadPoolSnapshot($"at attempt {attempt}");
            await client.ConnectAsync();
            timeline?.Mark("ipc", $"ConnectUntilInventoryLoadedAsync attempt {attempt}: availability={client.Current.Availability} (detail text withheld: free-form)");
            if (client.ServiceNicList is not null) return;
            if (attempt < maxAttempts) await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
        Assert.True(client.ServiceNicList is not null,
            $"Service never loaded its NIC inventory after {maxAttempts} connect attempts " +
            $"(availability: {client.Current.Availability}, detail: {client.Current.Detail}).");
    }

    [Fact]
    public async Task EndToEnd_StatisticsReflectRealEngineTraffic_ThenServiceStopIsUnavailable()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        ConnectionEngine? engine = null;
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
            engine = new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

        await using var client = CreateClient(pipeName);
        await client.ConnectAsync();
        Assert.NotNull(engine);

        // Real traffic: one engine connection to a loopback TCP sink.
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        EngineConnection connection = await engine!.OpenAsync(new IPEndPoint(IPAddress.Loopback, sink.Port));
        byte[] payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        int sent = await connection.SendAsync(payload);
        Assert.Equal(payload.Length, sent);
        connection.Close();

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < payload.Length && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(payload.Length, sink.BytesReceived);

        // The statistics method must report the engine's real accounting — not fabricated numbers.
        await client.RefreshAsync();
        Assert.Equal(ServiceAvailability.Connected, client.Current.Availability);
        Assert.Equal(payload.Length, client.Current.Statistics!.TotalBytesSent);
        Assert.True(client.Current.HasLiveStatistics);

        // After the service stops, the GUI maps the next refresh to Unavailable explicitly.
        await host.StopAsync();
        await client.RefreshAsync();
        Assert.Equal(ServiceAvailability.Unavailable, client.Current.Availability);
        Assert.Null(client.Current.Statistics);
    }

    [Fact]
    public async Task AcceptLoopFaults_ExceedingBudget_MoveHostToErrorState()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        int pipeCreations = 0;
        Func<NamedPipeServerStream> faultingFactory = () =>
        {
            if (Interlocked.Increment(ref pipeCreations) == 1)
                return TestPipes.CreateServer(pipeName); // first pipe OK
            throw new IOException("synthetic persistent pipe fault");
        };

        MultiLANServiceOptions options = new()
        {
            PipeName = pipeName,
            NicRefreshInterval = TimeSpan.FromHours(1),
            AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
            MaxAcceptLoopRetries = 2, // give up after 3 consecutive faults
        };

        await using var host = new MultiLANServiceHost(
            options, adapterSource: source, pipeFactory: faultingFactory,
            acceptRetryDelay: () => TimeSpan.FromMilliseconds(5));
        await host.StartAsync();
        Assert.Equal(IpcServiceState.Running, host.State);

        // Occupy the first pipe (handler stays alive), so the loop must re-create — and
        // every re-creation fails, exhausting the retry budget.
        using var occupier = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await occupier.ConnectAsync(connectCts.Token);

        DateTime limit = DateTime.UtcNow.AddSeconds(10);
        while (host.State != IpcServiceState.Error && DateTime.UtcNow < limit)
            await Task.Delay(20);

        Assert.Equal(IpcServiceState.Error, host.State);
        Assert.True(Volatile.Read(ref pipeCreations) > 1); // re-creations were attempted
        await host.IpcFailed.WaitAsync(TimeSpan.FromSeconds(10)); // what makes the process exit (VELO-87)

        await host.StopAsync(); // must still stop cleanly from the Error state
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

    /// <summary>VELO-87: only an exhausted retry budget is fatal — nothing here may end the process.</summary>
    [Fact]
    public async Task RecoveredFaults_ClientDisconnects_AndStop_NeverSignalIpcFailure()
        => await FailureTimeline.RunTrackedAsync(output, nameof(RecoveredFaults_ClientDisconnects_AndStop_NeverSignalIpcFailure),
            RecoveredFaultsBodyAsync); // VELO-330: on failure the timeline dump helps tell pipe-connect stalls apart from other waits

    private async Task RecoveredFaultsBodyAsync(FailureTimeline timeline)
    {
        string pipeName = UniquePipeName();
        int pipeCreations = 0;
        Func<NamedPipeServerStream> flakyFactory = () =>
        {
            int attempt = Interlocked.Increment(ref pipeCreations); // same semantics: attempts 2 and 3 fail by design
            timeline.Mark("pipe-server", $"creation #{attempt} begin (host accept loop)");
            if (attempt is 2 or 3)
            {
                timeline.Mark("pipe-server", $"creation #{attempt} EXCEPTION IOException: synthetic transient pipe fault (by design — the retry budget must recover)");
                throw new IOException("synthetic transient pipe fault");
            }
            NamedPipeServerStream server = TestPipes.CreateServer(pipeName);
            timeline.Mark("pipe-server", $"creation #{attempt} end");
            return server;
        };
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: new MutableAdapterSource(), pipeFactory: flakyFactory);
        await timeline.TrackAsync("host", "StartAsync", () => host.StartAsync());

        // More abrupt disconnects than the retry budget (5), across the two pipe faults.
        for (int i = 0; i < 10; i++)
        {
            using var vanishing = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            await timeline.TrackAsync("pipe-connect", $"vanishing#{i} ConnectAsync (client timeout 10000ms)",
                () => vanishing.ConnectAsync(10_000));
        }

        await using var client = CreateClient(pipeName);
        await ConnectUntilInventoryLoadedAsync(client, timeline);
        timeline.Mark("state", $"pipeCreations={Volatile.Read(ref pipeCreations)} hostState={host.State} availability={client.Current.Availability}");
        Assert.True(Volatile.Read(ref pipeCreations) > 3);
        Assert.Equal(IpcServiceState.Running, host.State);

        await timeline.TrackAsync("host", "StopAsync", () => host.StopAsync());
        Assert.Equal(IpcServiceState.Stopped, host.State);
        Assert.False(host.IpcFailed.IsCompleted);
    }

    // ---- NIC health (VELO-15) ----------------------------------------------------------------

    [Fact]
    public async Task NicList_ReportsHealthState_ForCandidates_NullForUntracked()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync(); // StartAsync seeds the inventory + health tracker

        IpcNicListResult nics = host.BuildNicList();

        IpcNicInfo etherA = Assert.Single(nics.Nics, n => n.Name == "ether-a");
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available, etherA.HealthState);
        IpcNicInfo tailscale = Assert.Single(nics.Nics, n => n.Name == "Tailscale");
        Assert.Null(tailscale.HealthState); // excluded/virtual adapters are not health-tracked
        Assert.Equal(string.Empty, tailscale.HealthReason);

        await host.StopAsync();
    }

    [Fact]
    public async Task LinkDownAndReaddition_HealthStateSurvivesEngineRebuilds()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time);
        await host.StartAsync();
        lock (engineBindingCounts) Assert.Equal(new[] { 2 }, engineBindingCounts);

        // ether-b link down: the binding set shrinks (engine rebuilt) and the health
        // tracker stops the NIC — the state must outlive the rebuild.
        source.SetOperationalStatus("ether-b", System.Net.NetworkInformation.OperationalStatus.Down);
        host.RefreshNow();
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts);
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Stopped,
            HealthOf(host.BuildNicList(), "ether-b"));

        // Link back up: engine rebuilt again, but the NIC stays stopped until the cooldown.
        source.SetOperationalStatus("ether-b", System.Net.NetworkInformation.OperationalStatus.Up);
        host.RefreshNow();
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1, 2 }, engineBindingCounts);
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Stopped,
            HealthOf(host.BuildNicList(), "ether-b"));

        // Cooldown elapsed: probe-eligible (rejoin requires a successful connection).
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Revalidating,
            HealthOf(host.BuildNicList(), "ether-b"));

        await host.StopAsync();
    }

    [Fact]
    public async Task DetectionFailure_KeepsPreviousHealthState()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));

        // Enumeration fails: the host keeps the previous inventory AND the previous
        // health state — a failed read must not fabricate "everything is down".
        source.FailNextGetAdapters = true;
        host.RefreshNow();
        source.FailNextGetAdapters = false;

        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));

        await host.StopAsync();
    }

    private static MultiLAN.Core.Health.NicHealthState? HealthOf(IpcNicListResult nics, string name)
    {
        IpcNicInfo nic = Assert.Single(nics.Nics, n => n.Name == name);
        return nic.HealthState;
    }
}