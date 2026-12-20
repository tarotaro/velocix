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

namespace MultiLAN.Service.Tests;

/// <summary>
/// Power-resume re-detection tests (VELO-69, docs/adr/0016): the host's
/// <see cref="IPowerResumeSignal"/> path turns resume notifications into immediate
/// refreshes through the <b>same</b> event path as the VELO-60 NIC change signal —
/// health state and the engine session react without waiting for the periodic tick,
/// bursts (and bursts mixed with NIC change notifications) coalesce, post-stop
/// notifications are dropped, the path re-subscribes on restart and coexists with
/// manual refreshes, and a resume-driven rebuild carries the statistics across
/// (docs/adr/0015 decision 2).
///
/// Synthetic adapter source + manual signal + manual clock keep everything deterministic;
/// the periodic interval is set to one hour so only the paths under test can refresh.
/// Real OS power events (WM_POWERBROADCAST on Windows) are NOT waited on — that boundary
/// is documented in the ADR and stays a Windows real-machine verification item
/// (docs/ACCEPTANCE_RUNBOOK.md §10).
/// </summary>
public class PowerResumeSignalHostTests
{
    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static Func<NamedPipeServerStream> TestPipeFactory(string pipeName)
        => () => new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8);

    private static MultiLANServiceOptions TestOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        NicRefreshInterval = TimeSpan.FromHours(1), // deterministic: tests drive the signal / RefreshNow()
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
    };

    /// <summary>Synthetic <see cref="IPowerResumeSignal"/>: tests raise resume notifications on demand.</summary>
    private sealed class ManualPowerResumeSignal : IPowerResumeSignal
    {
        private int _raiseCount;
        public event EventHandler? Resumed;
        public int RaiseCount => Volatile.Read(ref _raiseCount);

        /// <summary>Raises one resume notification (simulates the OS reporting "resumed").</summary>
        public void Raise()
        {
            Interlocked.Increment(ref _raiseCount);
            Resumed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Synthetic <see cref="INicChangeSignal"/> (local copy): for the mixed-burst test.</summary>
    private sealed class ManualNicChangeSignal : INicChangeSignal
    {
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Polls a condition until it holds (the drain task runs asynchronously).</summary>
    private static async Task WaitUntilAsync(string what, Func<bool> condition, int timeoutMs = 5_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out after {timeoutMs} ms waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private static MultiLAN.Core.Health.NicHealthState? HealthOf(IpcNicListResult nics, string name)
    {
        IpcNicInfo nic = Assert.Single(nics.Nics, n => n.Name == name);
        return nic.HealthState;
    }

    [Fact]
    public async Task Resume_TriggersImmediateRefresh_HealthAndEngineReactWithoutThePeriodicTick()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time, powerResumeSignal: signal);
        await host.StartAsync();
        lock (engineBindingCounts) Assert.Equal(new[] { 2 }, engineBindingCounts);
        int adaptersAtStart = source.GetAdaptersCalls;

        // The adapter situation changed while the machine was "asleep" (link down) and a
        // single resume notification arrives: no RefreshNow(), no periodic tick — the
        // health tracker and the engine session must still react immediately.
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();

        // Wait for BOTH halves of the reaction: the health observation lands first, the
        // engine rebuild follows inside the same refresh.
        await WaitUntilAsync("ether-b reported Stopped via the power-resume path", () =>
        {
            bool stopped = HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped;
            lock (engineBindingCounts) return stopped && engineBindingCounts.Count == 2;
        });
        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts); // engine rebuilt too
        Assert.True(source.GetAdaptersCalls > adaptersAtStart); // a real re-detection ran

        await host.StopAsync();
    }

    [Fact]
    public async Task Resume_Burst_CoalescesIntoASingleRebuild()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), powerResumeSignal: signal);
        await host.StartAsync();
        int adaptersAtStart = source.GetAdaptersCalls;

        // A burst of 20 resume notifications (one physical resume — the OS typically
        // raises several: automatic + user-input + display power-setting change): the
        // shared drain coalesces them, so the binding set changes exactly once.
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
    public async Task Resume_MixedWithNicChangeNotifications_SharedDrainCoalesces()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var nicSignal = new ManualNicChangeSignal();
        var powerSignal = new ManualPowerResumeSignal();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName),
            nicChangeSignal: nicSignal, powerResumeSignal: powerSignal);
        await host.StartAsync();
        int adaptersAtStart = source.GetAdaptersCalls;

        // One physical resume that ALSO changed the NIC set: both signals fire for the
        // same event. The shared drain (same pending flag, same task, same gate) must
        // coalesce the mixed burst into one rebuild — identical rules for both sources.
        source.Remove("ether-b");
        nicSignal.Raise();
        powerSignal.Raise();
        nicSignal.Raise();
        powerSignal.Raise();

        await WaitUntilAsync("the mixed burst settled into one rebuild",
            () => { lock (engineBindingCounts) return engineBindingCounts.Count == 2; });
        await Task.Delay(300);

        lock (engineBindingCounts) Assert.Equal(new[] { 2, 1 }, engineBindingCounts);
        Assert.True(source.GetAdaptersCalls - adaptersAtStart <= 6,
            $"expected coalescing, got {source.GetAdaptersCalls - adaptersAtStart} re-detections for 4 mixed notifications");

        await host.StopAsync();
    }

    [Fact]
    public async Task Resume_AfterStop_IsDroppedAndTouchesNothing()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            powerResumeSignal: signal);
        await host.StartAsync();
        await host.StopAsync();

        int adaptersAtStop = source.GetAdaptersCalls;
        signal.Raise(); // resume notification after the host stopped: must be dropped, never throw
        signal.Raise();
        await Task.Delay(250);

        Assert.Equal(adaptersAtStop, source.GetAdaptersCalls); // no refresh ran
        Assert.Equal(IpcServiceState.Stopped, host.State);

        await host.StartAsync(); // the host remains usable after dropped notifications
        Assert.Equal(IpcServiceState.Running, host.State);
        await host.StopAsync();
    }

    [Fact]
    public async Task Restart_ResubscribesTheSignal()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName),
            powerResumeSignal: signal);

        await host.StartAsync();
        await host.StopAsync();
        await host.StartAsync(); // second lifetime: the host must subscribe again

        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();
        await WaitUntilAsync("ether-b Stopped in the second lifetime",
            () => HealthOf(host.BuildNicList(), "ether-b") == MultiLAN.Core.Health.NicHealthState.Stopped);

        await host.StopAsync();
    }

    [Fact]
    public async Task Resume_WithoutInventoryChange_RefreshesButKeepsTheEngine()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        List<ConnectionEngine> engines = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            var engine = new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
            lock (engines) engines.Add(engine);
            return engine;
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), powerResumeSignal: signal);
        await host.StartAsync();
        int adaptersAtStart = source.GetAdaptersCalls;
        ConnectionEngine engineAtStart;
        lock (engines) { Assert.Single(engines); engineAtStart = engines[0]; }

        // The common resume case: the machine woke up and NOTHING changed (no docking,
        // no link renegotiation). A re-detection must still run (the notification is a
        // trigger, not a state claim) but must NOT churn the engine session — the same
        // engine instance keeps serving (statistics/health history untouched).
        signal.Raise();
        await WaitUntilAsync("the resume-triggered refresh ran",
            () => source.GetAdaptersCalls > adaptersAtStart);
        await Task.Delay(150); // give any spurious rebuild the chance to show up

        lock (engines)
        {
            Assert.Single(engines); // no rebuild: the engine session was not disturbed
            Assert.Same(engineAtStart, engines[0]);
        }
        Assert.Equal(MultiLAN.Core.Health.NicHealthState.Available,
            HealthOf(host.BuildNicList(), "ether-a"));

        await host.StopAsync();
    }

    [Fact]
    public async Task EventPath_CoexistsWithManualRefresh_OnTheSharedGate()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        var time = new ManualTimeProvider();
        List<int> engineBindingCounts = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            lock (engineBindingCounts) engineBindingCounts.Add(bindings.Count);
            return new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), timeProvider: time, powerResumeSignal: signal);
        await host.StartAsync();

        // Power-resume path first: link down (as observed right after a resume) converges.
        source.SetOperationalStatus("ether-b", OperationalStatus.Down);
        signal.Raise();
        await WaitUntilAsync("ether-b Stopped via the power-resume path",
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
    public async Task ResumeDrivenRebuild_StatisticsHistorySurvives_OverIpc()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        var signal = new ManualPowerResumeSignal();
        List<ConnectionEngine> engines = new();
        EngineSession.EngineFactory factory = (bindings, linkSpeeds, options) =>
        {
            var engine = new ConnectionEngine(bindings, options, linkSpeeds: linkSpeeds);
            lock (engines) engines.Add(engine);
            return engine;
        };

        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, engineFactory: factory,
            pipeFactory: TestPipeFactory(pipeName), powerResumeSignal: signal);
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

        // NIC removal (as a docking event during sleep could do) + resume notification:
        // the engine session rebuilds (generation 2) and the statistics IPC projection
        // must still report generation 1's accounting (docs/adr/0015 decision 2 — the
        // power path reuses the very same rebuild/accumulator machinery).
        source.Remove("ether-b");
        signal.Raise();
        await WaitUntilAsync("the resume-driven rebuild completed",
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
