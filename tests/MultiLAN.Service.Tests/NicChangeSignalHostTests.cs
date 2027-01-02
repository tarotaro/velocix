using System.Net;
using System.Net.NetworkInformation;
using System.IO.Pipes;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Engine;
using Xunit;
using Xunit.Abstractions;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Event-driven re-detection tests (VELO-60, docs/adr/0015): the host's
/// <see cref="INicChangeSignal"/> path turns notifications into immediate refreshes —
/// health state and the engine session react without waiting for the periodic tick —
/// while bursts coalesce, stale/out-of-order notifications stay harmless, flap damping
/// and the new-connection-only contract survive, post-stop notifications are dropped,
/// and the path coexists with manual/periodic refreshes.
///
/// Synthetic adapter source + manual signal + manual clock keep everything deterministic;
/// the periodic interval is set to one hour so only the paths under test can refresh.
/// Real OS events (NetworkChange on Windows) are NOT waited on — that boundary is
/// documented in the ADR and stays a Windows real-machine verification item.
/// </summary>
public class NicChangeSignalHostTests(ITestOutputHelper output)
{
    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static Func<NamedPipeServerStream> TestPipeFactory(string pipeName)
        => () => TestPipes.CreateServer(pipeName);

    private static MultiLANServiceOptions TestOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        NicRefreshInterval = TimeSpan.FromHours(1), // deterministic: tests drive the signal / RefreshNow()
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
    };

    /// <summary>Synthetic <see cref="INicChangeSignal"/>: tests raise notifications on demand.</summary>
    private sealed class ManualNicChangeSignal : INicChangeSignal
    {
        private readonly FailureTimeline? _timeline; // VELO-330: optional diagnostic recording (test-only, no behavior change)
        private int _raiseCount;
        public event EventHandler? Changed;
        public int RaiseCount => Volatile.Read(ref _raiseCount);

        public ManualNicChangeSignal(FailureTimeline? timeline = null) => _timeline = timeline;

        /// <summary>Raises one notification (simulates the OS reporting "something changed").</summary>
        public void Raise()
        {
            EventHandler? handler = Changed;
            int raise = Interlocked.Increment(ref _raiseCount);
            // VELO-330: "subscribers" separates "host never resubscribed" from "host subscribed but the
            // async update never converged"; the handler here is the host's synchronous entry point only —
            // its return says nothing about whether the update task started or completed.
            _timeline?.Mark("nic-signal", $"raise #{raise} begin: subscribers={handler?.GetInvocationList().Length ?? 0}");
            handler?.Invoke(this, EventArgs.Empty);
            _timeline?.Mark("nic-signal", $"raise #{raise}: synchronous handler entry returned (async update task start/completion is not implied)");
        }
    }

    /// <summary>Polls a condition until it holds (the drain task runs asynchronously).</summary>
    private static async Task WaitUntilAsync(string what, Func<bool> condition, int timeoutMs = 5_000,
        FailureTimeline? timeline = null, Func<string>? stateAtTimeout = null) // VELO-330: optional diagnostics only
    {
        timeline?.Mark("wait", $"begin: {what} (timeout {timeoutMs} ms)");
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int polls = 0;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                string state = "n/a";
                try { state = stateAtTimeout?.Invoke() ?? "n/a"; }
                catch (Exception ex) { state = $"state snapshot failed: {ex.GetType().Name}"; }
                timeline?.Mark("wait", $"TIMEOUT after {polls} polls: {what}; state at timeout: {state}");
                Assert.Fail($"Timed out after {timeoutMs} ms waiting for: {what}");
            }
            polls++;
            await Task.Delay(20);
        }
        timeline?.Mark("wait", $"ok after {polls} polls: {what}");
    }

    private static MultiLAN.Core.Health.NicHealthState? HealthOf(IpcNicListResult nics, string name)
    {
        IpcNicInfo nic = Assert.Single(nics.Nics, n => n.Name == name);
        return nic.HealthState;
    }

    [Fact]
    public async Task Signal_TriggersImmediateRefresh_HealthAndEngineReactWithoutThePeriodicTick()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time, nicChangeSignal: signal);
        await host.StartAsync();
        lock (engineBindingCounts) Assert.Equal(new[] { 2 }, engineBindingCounts);
        int adaptersAtStart = source.GetAdaptersCalls;

        // ether-b link down + a single notification: no RefreshNow(), no periodic tick —
        // the health tracker and the engine session must still react immediately.
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();

        // Wait for BOTH halves of the reaction: the health observation lands first, the
        // engine rebuild follows inside the same refresh.
        await WaitUntilAsync("ether-b reported Stopped via the event path", () =>
        {
            bool stopped = HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped;
            lock (engineBindingCounts) return stopped && engineBindingCounts.Count == 2;
        });
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts); // engine rebuilt too
        Assert.True(source.GetAdaptersCalls > adaptersAtStart); // a real re-detection ran

        await host.StopAsync();
    }

    [Fact]
    public async Task Signal_Burst_CoalescesIntoASingleRebuild()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), nicChangeSignal: signal);
        await host.StartAsync();
        int adaptersAtStart = source.GetAdaptersCalls;

        // A burst of 20 notifications (one physical change): the drain coalesces them,
        // so the binding set changes exactly once — exactly one engine rebuild.
        source.Remove("ether-b");
        for (int i = 0; i < 20; i++) signal.Raise();

        await WaitUntilAsync("the burst settled into one rebuild",
            () => { lock (engineBindingCounts) return engineBindingCounts.Count == 2; });
        await Task.Delay(300); // give any coalesced follow-up refresh the chance to run

        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts);
        // Bounded re-detections: a handful at most for 20 notifications (not 20).
        Assert.True(source.GetAdaptersCalls - adaptersAtStart <= 6,
            $"expected coalescing, got {source.GetAdaptersCalls - adaptersAtStart} re-detections for 20 notifications");

        await host.StopAsync();
    }

    [Fact]
    public async Task Signal_AfterRevert_ConvergesToCurrentInventory_FlapStaysDamped()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time, nicChangeSignal: signal);
        await host.StartAsync();

        // Link down (notification 1): stopped + rebuilt.
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();
        await WaitUntilAsync("ether-b Stopped",
            () => HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped);

        // Short flap — link back up (notification 2) well within the cooldown: the fresh
        // detection restores the binding (engine rebuilt), but the health tracker keeps
        // the NIC stopped until the cooldown elapses (flap damping is not bypassed).
        source.SetOperationalStatus("ether-b", OperationalStatus.Up);
        signal.Raise();
        await WaitUntilAsync("the binding set restored after link-up",
            () => { lock (engineBindingCounts) return engineBindingCounts.Count == 3; });
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Stopped,
            HealthOf(host.BuildNicList(), "ether-b"));

        // Cooldown elapsed + another notification: probe-eligible (rejoin still requires a
        // successful connection — the event path never fabricates health).
        time.Advance(TimeSpan.FromSeconds(31));
        signal.Raise();
        await WaitUntilAsync("ether-b Revalidating after the cooldown",
            () => HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Revalidating);

        await host.StopAsync();
    }

    [Fact]
    public async Task Signal_AfterStop_IsDroppedAndTouchesNothing()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            nicChangeSignal: signal);
        await host.StartAsync();
        await host.StopAsync();

        int adaptersAtStop = source.GetAdaptersCalls;
        signal.Raise(); // notification after the host stopped: must be dropped, never throw
        signal.Raise();
        await Task.Delay(250);

        Assert.Equal(adaptersAtStop, source.GetAdaptersCalls); // no refresh ran
        Assert.Equal(IpcServiceState.Stopped, host.State);

        await host.StartAsync(); // the host remains usable after dropped notifications
        Assert.Equal(IpcServiceState.Running, host.State);
        await host.StopAsync();
    }

    [Fact]
    public async Task Signal_DetectionFailure_KeepsPreviousHealthState()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            nicChangeSignal: signal);
        await host.StartAsync();
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));
        int adaptersAtStart = source.GetAdaptersCalls;

        // The event path hits a failing enumeration: same fail-safe contract as the
        // periodic path — previous inventory and health state are kept, nothing fabricated.
        source.FailNextGetAdapters = true;
        signal.Raise();
        await WaitUntilAsync("the event-triggered refresh attempted detection",
            () => source.GetAdaptersCalls > adaptersAtStart);
        source.FailNextGetAdapters = false;
        await Task.Delay(100);

        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));

        // A later, healthy notification still converges normally.
        signal.Raise();
        await WaitUntilAsync("the follow-up refresh ran",
            () => source.GetAdaptersCalls > adaptersAtStart + 1);
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));

        await host.StopAsync();
    }

    [Fact]
    public async Task Restart_ResubscribesTheSignal()
        => await FailureTimeline.RunTrackedAsync(output, nameof(Restart_ResubscribesTheSignal),
            RestartResubscribesBodyAsync); // VELO-330: on failure the dump separates signal issuance, subscription and update-wait

    private async Task RestartResubscribesBodyAsync(FailureTimeline timeline)
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal(timeline);
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            nicChangeSignal: signal);

        await timeline.TrackAsync("host", "lifetime 1 StartAsync", () => host.StartAsync());
        await timeline.TrackAsync("host", "lifetime 1 StopAsync", () => host.StopAsync());
        await timeline.TrackAsync("host", "lifetime 2 StartAsync", () => host.StartAsync()); // second lifetime: the host must subscribe again

        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();
        await WaitUntilAsync("ether-b Stopped in the second lifetime",
            () => HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped,
            timeline: timeline,
            stateAtTimeout: () => $"raiseCount={signal.RaiseCount}, getAdaptersCalls={source.GetAdaptersCalls}, ether-b health={SafeHealthOf(host)}");

        await timeline.TrackAsync("host", "final StopAsync", () => host.StopAsync());
    }

    /// <summary>VELO-330: timeout-snapshot helper — never throws, so the dump cannot mask the wait failure.</summary>
    private static string SafeHealthOf(MultiLANServiceHost host)
    {
        try
        {
            return HealthOf(host.BuildNicList(), "ether-b")?.ToString() ?? "null";
        }
        catch (Exception ex)
        {
            return $"unavailable ({ex.GetType().Name})"; // exception message withheld: free-form value
        }
    }

    [Fact]
    public async Task EventPath_CoexistsWithManualRefresh_OnTheSharedGate()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time, nicChangeSignal: signal);
        await host.StartAsync();

        // Event path first: link down converges.
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();
        await WaitUntilAsync("ether-b Stopped via the event path",
            () => HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped);

        // Manual refresh afterwards still works on the shared gate (no deadlock, no lost
        // state): an address change on ether-a is applied and forces revalidation. The
        // address is part of the binding tuple, so the set changed and the engine rebuilt
        // — ether-a is still a candidate (revalidating NICs stay candidates), ether-b is
        // still down, so the new engine carries 1 binding.
        source.SetAddress("ether-a", "127.0.0.2");
        host.RefreshNow();
        await WaitUntilAsync("ether-a revalidating and the engine rebuilt", () =>
        {
            bool revalidating = HealthOf(host.BuildNicList(), "ether-a") == MultiLAN.Core.Health.NicHealthState.Revalidating;
            lock (engineBindingCounts) return revalidating && engineBindingCounts.Count == 3;
        });
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1, 1 }, engineBindingCounts);

        await host.StopAsync();
    }

    [Fact]
    public async Task EventDrivenRebuild_StatisticsHistorySurvives_OverIpc()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualNicChangeSignal();
        List<ConnectionEngine> engines = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            var engine = new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
            lock (engines) engines.Add(engine);
            return engine;
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), nicChangeSignal: signal);
        await host.StartAsync();

        await using var client = new IpcServiceConnection(
            new IpcServiceConnectionOptions
            {
                PipeName = pipeName,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                RequestTimeout = TimeSpan.FromSeconds(5),
            },
            new NamedPipeIpcTransport(new IpcServiceConnectionOptions
            {
                PipeName = pipeName,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                RequestTimeout = TimeSpan.FromSeconds(5),
            }));
        await client.ConnectAsync();
        Assert.NotNull(client.ServiceNicList);

        // Real traffic on generation 1 through the service's engine.
        ConnectionEngine firstEngine;
        lock (engines) { Assert.Single(engines); firstEngine = engines[0]; }
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        int payloadBytes = 64 * 1024;
        await using (EngineConnection connection = await firstEngine.OpenAsync(
                         new IPEndPoint(IPAddress.Loopback, sink.Port)))
        {
            byte[] payload = new byte[payloadBytes];
            Random.Shared.NextBytes(payload);
            Assert.Equal(payloadBytes, await connection.SendAsync(payload));
        }
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < payloadBytes && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(payloadBytes, sink.BytesReceived);

        await client.RefreshAsync();
        Assert.Equal(payloadBytes, client.Current.Statistics!.TotalBytesSent);

        // NIC removal + notification: the engine session rebuilds (generation 2) and the
        // statistics IPC projection must still report generation 1's accounting.
        source.Remove("ether-b");
        signal.Raise();
        await WaitUntilAsync("the event-driven rebuild completed",
            () => { lock (engines) return engines.Count == 2; });

        await client.RefreshAsync();
        Assert.Equal(ServiceAvailability.Connected, client.Current.Availability);
        Assert.Equal(payloadBytes, client.Current.Statistics!.TotalBytesSent); // history carried
        Assert.Equal(1, client.Current.Statistics!.TotalConnections);
        Assert.Equal(0, client.Current.Statistics!.Established); // gauges: generation 2 is idle
        MultiLAN.Core.Engine.NicStatistics etherA =
            Assert.Single(client.Current.Statistics!.PerNic, n => n.NicName == "ether-a");
        Assert.Equal(payloadBytes, etherA.BytesSent);

        await host.StopAsync();
    }
}
