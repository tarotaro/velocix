using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// The browser-acceleration onboarding (VELO-56) front-ends VELO-54's system-proxy state machine.
/// These tests drive it through the real <see cref="SystemProxyManagerControl"/> over the in-memory
/// WinINET store so the GUI behaviour (consent gating, conflict reporting, drift, honest apply /
/// restore verification, localization) is exercised end to end on any OS.
/// </summary>
public sealed class BrowserAccelerationViewModelTests
{
    private const string Endpoint = "127.0.0.1:18080";

    private static (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) New(
        WinInetProxySettings? initial = null,
        Func<string, string, bool>? confirm = null,
        AppLanguage language = AppLanguage.Japanese,
        Func<bool>? isLocalProxyRunning = null,
        ProxyControlGate? gate = null)
    {
        var store = new InMemorySystemProxyStore(initial ?? WinInetProxySettings.Direct);
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var loc = new LocalizationManager(language);
        var vm = new BrowserAccelerationViewModel(control, loc, () => Endpoint, confirm ?? ((_, _) => true), isLocalProxyRunning, gate: gate);
        return (vm, store);
    }

    [Fact]
    public void WhenUnavailable_NotSupportedAndCannotEnable()
    {
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct) { IsAvailable = false };
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var vm = new BrowserAccelerationViewModel(control, new LocalizationManager(), () => Endpoint, (_, _) => true);

        Assert.False(vm.IsSupported);
        Assert.False(vm.CanEnable);
        Assert.False(vm.CanDisable);
    }

    [Fact]
    public async Task Enable_WithConsent_OnCleanSystem_TurnsOn()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New();

        await vm.EnableAsync();

        Assert.True(vm.IsManaged);
        Assert.True(vm.CanDisable);
        Assert.False(vm.CanEnable);
        Assert.Contains(Endpoint, vm.AppliedServerText);
        Assert.True(store.Current.ProxyEnabled);
        Assert.Equal(Endpoint, store.Current.ProxyServer);
    }

    [Fact]
    public async Task Enable_Declined_ChangesNothing()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(confirm: (_, _) => false);

        await vm.EnableAsync();

        Assert.False(vm.IsManaged);
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.Declined"), vm.Message);
    }

    [Fact]
    public async Task Enable_WithNoConfirmCallback_IsRefused()
    {
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var vm = new BrowserAccelerationViewModel(control, new LocalizationManager(), () => Endpoint, confirm: null);

        await vm.EnableAsync();

        Assert.False(vm.IsManaged);
        Assert.Equal(0, store.WriteCount);
    }

    [Fact]
    public async Task Enable_WhenForeignProxyPresent_ReportsConflictAndStaysOff()
    {
        var foreign = new WinInetProxySettings { ProxyEnabled = true, ProxyServer = "proxy.corp:8080", DirectConnection = false };
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(foreign);

        await vm.EnableAsync();

        Assert.False(vm.IsManaged);
        Assert.Equal(foreign, store.Current);          // not overwritten
        Assert.Contains(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.Conflict.ExistingProxy"), vm.Message);
    }

    [Fact]
    public async Task Disable_AfterEnable_RestoresAndTurnsOff()
    {
        var original = new WinInetProxySettings { DirectConnection = true, ProxyBypass = "<local>" };
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(original);
        await vm.EnableAsync();

        await vm.DisableAsync();

        Assert.False(vm.IsManaged);
        Assert.False(vm.NeedsRestoreRetry);
        Assert.Equal(original, store.Current);
    }

    [Fact]
    public async Task Enable_WhenWriteSilentlyDoesNotTake_ReportsVerifyFailedButStaysManaged()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New();
        store.StickyValue = WinInetProxySettings.Direct;   // write "succeeds" but nothing changes

        await vm.EnableAsync();

        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.Result.VerifyFailed"), vm.Message);
        Assert.True(vm.IsManaged);     // backup kept so the user can stop/restore
        Assert.True(vm.CanDisable);
    }

    [Fact]
    public async Task Disable_WhenRestoreDoesNotVerify_SetsNeedsRetry()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New();
        await vm.EnableAsync();
        store.StickyValue = store.Current;   // restore write cannot take

        await vm.DisableAsync();

        Assert.True(vm.NeedsRestoreRetry);
        Assert.True(vm.IsManaged);           // still managed; backup kept for retry
    }

    [Fact]
    public async Task Refresh_DetectsDriftWhenSomethingElseChangesProxy()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New();
        await vm.EnableAsync();

        store.Write(new WinInetProxySettings { ProxyEnabled = true, ProxyServer = "other:3128", DirectConnection = false });
        vm.RefreshStatus();

        Assert.True(vm.IsDrifted);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.State.Drifted"), vm.StateText);
    }

    [Fact]
    public void OutOfScope_AlwaysShown_AndLocalized()
    {
        (BrowserAccelerationViewModel vm, _) = New(language: AppLanguage.English);
        Assert.Contains("QUIC", vm.OutOfScopeText);
        Assert.Contains("TLS", vm.OutOfScopeText);
    }

    [Fact]
    public async Task StateText_FollowsLanguage()
    {
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var loc = new LocalizationManager(AppLanguage.Japanese);
        var vm = new BrowserAccelerationViewModel(control, loc, () => Endpoint, (_, _) => true);
        await vm.EnableAsync();

        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.State.On"), vm.StateText);
        loc.Language = AppLanguage.English;
        Assert.Equal(LocalizationManager.Get(AppLanguage.English, "BrowserAccel.State.On"), vm.StateText);
    }

    // ---- VELO-56 review M1: the local-proxy gate ------------------------------------------

    [Fact]
    public void GateClosed_CannotEnable_AndExplainsWhy()
    {
        (BrowserAccelerationViewModel vm, _) = New(isLocalProxyRunning: () => false);

        Assert.False(vm.IsLocalProxyRunning);
        Assert.False(vm.CanEnable);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.GateBlocked"), vm.GateBlockedText);
        Assert.Equal(string.Empty, vm.GateWarningText); // not managed yet: no warning, just the block
    }

    [Fact]
    public async Task GateClosed_EnableAsync_WritesNothing()
    {
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(isLocalProxyRunning: () => false);

        await vm.EnableAsync(); // CanEnable is false: the command is inert

        Assert.False(vm.IsManaged);
        Assert.Equal(0, store.WriteCount);
    }

    [Fact]
    public async Task GateClosesBetweenCheckAndClick_EnableAsync_RefusesAtExecutionTime()
    {
        bool running = true;
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(isLocalProxyRunning: () => running);
        Assert.True(vm.CanEnable);

        running = false; // the local proxy stopped after the button became enabled
        await vm.EnableAsync();

        Assert.False(vm.IsManaged);
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.GateBlocked"), vm.Message);
    }

    [Fact]
    public async Task GateClosedWhileManaged_WarnsExplicitly_ButStillAllowsRestore()
    {
        bool running = true;
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(isLocalProxyRunning: () => running);
        await vm.EnableAsync();
        Assert.True(vm.IsManaged);

        running = false;
        vm.NotifyServiceStateChanged(); // dashboard snapshot: proxy stopped underneath us

        Assert.True(vm.CanDisable); // restoring can only re-establish connectivity: never gated
        Assert.Equal(string.Empty, vm.GateBlockedText);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.GateWarning"), vm.GateWarningText);

        await vm.DisableAsync(); // still possible while the gate is closed
        Assert.False(vm.IsManaged);
        Assert.Equal(string.Empty, vm.GateWarningText);
    }

    [Fact]
    public void NoGateWired_LegacyBehaviour_EnableDependsOnConsentOnly()
    {
        (BrowserAccelerationViewModel vm, _) = New(); // isLocalProxyRunning: null

        Assert.True(vm.IsLocalProxyRunning);
        Assert.True(vm.CanEnable);
        Assert.Equal(string.Empty, vm.GateBlockedText);
    }

    [Fact]
    public void GateText_FollowsLanguage()
    {
        (BrowserAccelerationViewModel vm, _) = New(isLocalProxyRunning: () => false);
        Assert.Contains("ローカルプロキシ", vm.GateBlockedText);

        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var vmEn = new BrowserAccelerationViewModel(control, new LocalizationManager(AppLanguage.English), () => Endpoint, (_, _) => true, () => false);
        Assert.Contains("local proxy", vmEn.GateBlockedText);
    }

    // ---- VELO-291 review P2 (round 2): the apply is ordered against the tray stop ---------------

    /// <summary>
    /// VELO-291 review P2 (round 2): a tray stop announced while the enable's apply waits on the
    /// shared gate must make the apply skip — the stop already took the listener down, and
    /// applying now would re-point the browsers at a dead endpoint.
    /// </summary>
    [Fact]
    public async Task SharedGate_StopAnnouncedWhileApplyWaits_ApplySkips()
    {
        var gate = new ProxyControlGate();
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(gate: gate);

        // Hold the gate with an in-flight operation (models the tray stop already running).
        var release = new TaskCompletionSource();
        Task holder = gate.RunAsync(() => release.Task);

        // The enable click queues on the gate: it captures the stop mark BEFORE waiting, then
        // suspends while the gate is held.
        Task enable = vm.EnableAsync();
        Assert.False(enable.IsCompleted); // waiting on the gate — nothing applied yet
        Assert.Equal(0, store.WriteCount);

        // The tray coordinator announces its stop while the apply waits (BeginStop runs before
        // the stop's own gate acquisition, so the mark advances inside the wait).
        gate.BeginStop();
        release.SetResult();
        await holder;
        await enable;

        Assert.Equal(0, store.WriteCount); // the apply skipped: nothing was written
        Assert.False(vm.IsManaged);
        Assert.False(vm.IsBusy);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.GateBlocked"), vm.Message);
    }

    /// <summary>
    /// Control for <see cref="SharedGate_StopAnnouncedWhileApplyWaits_ApplySkips"/>: the same
    /// held gate with NO stop announced — once the apply owns the gate it proceeds and writes
    /// exactly once.
    /// </summary>
    [Fact]
    public async Task SharedGate_NoStopAnnounced_ApplyProceeds()
    {
        var gate = new ProxyControlGate();
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(gate: gate);

        var release = new TaskCompletionSource();
        Task holder = gate.RunAsync(() => release.Task);

        Task enable = vm.EnableAsync();
        Assert.False(enable.IsCompleted);

        release.SetResult();
        await holder;
        await enable;

        Assert.Equal(1, store.WriteCount); // applied exactly once
        Assert.True(vm.IsManaged);
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// VELO-291 review P2 (round 3): holds the REAL stop coordinator's response mid-stop —
    /// the tray stop has been sent and is in flight, the service still reports Running —
    /// then enables browser acceleration. The stop completes after the click; the apply must
    /// then see the stopped state it just observed and write nothing. The stop mark alone
    /// cannot catch this order (the click captures the mark AFTER BeginStop already ran),
    /// so this test drives the live running-state re-check inside the gate.
    /// </summary>
    [Fact]
    public async Task EnableWhileTrayStopIsInFlight_ServiceReportsStoppedWhenApplyRuns_NothingWritten()
    {
        var service = new HeldStopProxyService();
        var systemProxy = new CountingSystemProxy();
        var gate = new ProxyControlGate();
        var coordinator = new AccelerationStopCoordinator(() => service.Current, service, systemProxy, gate);
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(
            isLocalProxyRunning: () => service.Current.Proxy?.State == IpcProxyState.Running,
            gate: gate);

        // 1. Tray stop starts and its service response is held: "stop" reached the service,
        //    the coordinator has announced the stop (mark advanced), but the listener is
        //    still up — the snapshot still says Running.
        Task<AccelerationStopResult> stop = coordinator.StopAsync();
        await Task.Yield(); // let the coordinator reach the held StopProxyAsync await
        Assert.Equal(["stop"], service.Commands);
        Assert.True(vm.IsLocalProxyRunning);
        Assert.True(gate.StopGeneration > 0);

        // 2. Enable while the stop is in flight: entry passes (still Running), the confirm
        //    is granted, and the apply queues behind the held stop on the shared gate.
        Task enable = vm.EnableAsync();
        Assert.False(enable.IsCompleted);
        Assert.Equal(0, store.WriteCount);

        // 3. Release the stop; it completes (listener down, WinINET restored).
        service.StopGate.SetResult(ProxyCommandResult.Ok(new IpcProxyStatusResult
        {
            State = IpcProxyState.Disabled,
            Enabled = false,
            Port = 18080,
        }));
        AccelerationStopResult stopResult = await stop;
        Assert.Equal(AccelerationStopServiceOutcome.Stopped, stopResult.ServiceStop);
        Assert.Equal(SystemProxyRestoreOutcome.NothingToRestore, stopResult.Restore);
        Assert.True(stopResult.Succeeded);
        Assert.Equal(1, systemProxy.DisableCount);

        // 4. The queued apply now runs: it re-checks the live state, sees the proxy stopped,
        //    and skips itself — no WinINET write can point the browsers at a dead listener.
        await enable;
        Assert.Equal(0, store.WriteCount);
        Assert.False(vm.IsManaged);
        Assert.False(vm.IsBusy);
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "BrowserAccel.GateBlocked"), vm.Message);
    }

    /// <summary>
    /// VELO-291 review P2 (round 3), consent-dialog variant: the enable click opens its
    /// confirmation dialog WHILE the tray stop is in flight, and the user only confirms
    /// after the stop has completed. The apply then runs against a stopped listener and
    /// must still write nothing — the re-check sits after the dialog wait, so the answer
    /// "yes" can never resurrect a stopped acceleration.
    /// </summary>
    [Fact]
    public async Task EnableConfirmDialogAnsweredAfterStopCompleted_NothingWritten()
    {
        var service = new HeldStopProxyService();
        var systemProxy = new CountingSystemProxy();
        var gate = new ProxyControlGate();
        var coordinator = new AccelerationStopCoordinator(() => service.Current, service, systemProxy, gate);

        // 1. Tray stop starts and its response is held BEFORE the user even clicks enable.
        Task<AccelerationStopResult> stop = coordinator.StopAsync();
        await Task.Yield(); // let the coordinator reach the held StopProxyAsync await
        Assert.Equal(["stop"], service.Commands);

        // 2. The user clicks enable; the confirm callback holds until the stop completes,
        //    then answers "yes" — the classic "dialog open while stop arrives" order.
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(
            isLocalProxyRunning: () => service.Current.Proxy?.State == IpcProxyState.Running,
            gate: gate,
            confirm: (_, _) =>
            {
                service.StopGate.SetResult(ProxyCommandResult.Ok(new IpcProxyStatusResult
                {
                    State = IpcProxyState.Disabled,
                    Enabled = false,
                    Port = 18080,
                }));
                Assert.True(stop.Wait(TimeSpan.FromSeconds(10)));
                return true;
            });

        await vm.EnableAsync();

        // 3. The stop completed; the apply re-checks, sees the stopped state, writes nothing.
        AccelerationStopResult stopResult = await stop;
        Assert.True(stopResult.Succeeded);
        Assert.Equal(0, store.WriteCount);
        Assert.False(vm.IsManaged);
        Assert.False(vm.IsBusy);
    }

    /// <summary>
    /// VELO-291 review P2 (round 4): Codex-win's stale-publish race end to end through the
    /// REAL stack — real <see cref="IpcServiceConnection"/> + real
    /// <see cref="AccelerationStopCoordinator"/> + real <see cref="ProxyControlGate"/> + the
    /// real view model — driven by <see cref="StaleObservationTransport"/>. A periodic-style
    /// refresh reads "Running", stalls on its last IPC read (the app-rules fetch), the tray
    /// stop completes and publishes "Disabled", and only then is the stale refresh released.
    /// Pre-fix the stale push republished Running over the stop's Disabled, so the enable
    /// click's entry check passed and the apply pointed WinINET at the stopped listener.
    /// Post-fix the observation-sequence guard discards the stale push and the click sees
    /// the stopped state — nothing is written.
    /// </summary>
    [Fact]
    public async Task StaleRefreshRepublishingRunningAfterStop_EnableWritesNothing()
    {
        var transport = new StaleObservationTransport();
        await using var connection = new IpcServiceConnection(transport: transport);
        var systemProxy = new CountingSystemProxy();
        var gate = new ProxyControlGate();
        var coordinator = new AccelerationStopCoordinator(() => connection.Current, connection, systemProxy, gate);
        (BrowserAccelerationViewModel vm, InMemorySystemProxyStore store) = New(
            isLocalProxyRunning: () => connection.Current.Proxy?.State == IpcProxyState.Running,
            gate: gate);

        // 1. Connect: the service reports the proxy Running (rules cached at r1).
        await connection.ConnectAsync();
        Assert.True(vm.IsLocalProxyRunning);

        // 2. New rules revision; a stale refresh reads proxy.status as Running, then stalls on
        //    its app-rules fetch — Codex-win's "polling waits on the app-rules response" window.
        transport.RulesRevision = "r2";
        Task stale = connection.RefreshAsync();
        await transport.StaleRulesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 3. The tray stop completes while the stale observation is mid-flight: the listener is
        //    down, WinINET is restored, and Disabled is published.
        AccelerationStopResult stopResult = await coordinator.StopAsync();
        Assert.True(stopResult.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Stopped, stopResult.ServiceStop);
        Assert.Equal(1, systemProxy.DisableCount);
        Assert.False(vm.IsLocalProxyRunning);

        // 4. Release the stale refresh. Pre-fix this republished Running over the stop's
        //    Disabled; post-fix the round-4 guard discards it (its observation is older).
        transport.RulesStallRelease.TrySetResult();
        await stale.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsLocalProxyRunning);

        // 5. The enable click now sees the stopped state at entry — no consent, no gate run,
        //    and no WinINET write can point the browsers at the stopped listener.
        await vm.EnableAsync();

        Assert.Equal(0, store.WriteCount);
        Assert.False(vm.IsManaged);
        Assert.False(vm.IsBusy);
        Assert.Equal(new[] { IpcMethods.ProxyStop }, transport.ProxyCommands);
    }

    /// <summary>
    /// VELO-291 review P2 (round 3): a service double whose stop response is held by a
    /// TaskCompletionSource, so a test can pin the window between "stop announced" and
    /// "stop completed". Start is never called here; the state flips to Disabled only when
    /// the held stop response is released (before StopProxyAsync returns).
    /// </summary>
    private sealed class HeldStopProxyService : IProxyControlConnection
    {
        public List<string> Commands { get; } = new();
        public TaskCompletionSource<ProxyCommandResult> StopGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private volatile ServiceSnapshot _snapshot = new()
        {
            Availability = ServiceAvailability.Connected,
            ProxyControlSupported = true,
            Proxy = new IpcProxyStatusResult { State = IpcProxyState.Running, Enabled = true, Port = 18080 },
        };

        public ServiceSnapshot Current => _snapshot;

        public Task<ServiceSnapshot> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(Current);

        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken ct = default) =>
            throw new NotSupportedException("The held-stop tests must never start the proxy.");

        public async Task<ProxyCommandResult> StopProxyAsync(CancellationToken ct = default)
        {
            Commands.Add("stop");
            ProxyCommandResult result = await StopGate.Task.ConfigureAwait(false);
            // The listener is down the moment the held stop response lands, BEFORE the
            // coordinator resumes — any apply that runs after this point must see it.
            _snapshot = new ServiceSnapshot
            {
                Availability = ServiceAvailability.Connected,
                ProxyControlSupported = true,
                Proxy = new IpcProxyStatusResult { State = IpcProxyState.Disabled, Enabled = false, Port = 18080 },
            };
            return result;
        }
    }

    /// <summary>
    /// VELO-291 review P2 (round 3): counts WinINET restore attempts for the held-stop
    /// tests. GetStatus/Enable are tripwires — the stop-only coordinator must never call
    /// them; Disable is the coordinator's restore and must run exactly once.
    /// </summary>
    private sealed class CountingSystemProxy : ISystemProxyControl
    {
        public int DisableCount { get; private set; }
        public bool IsSupported => true;

        public SystemProxyStatus GetStatus() => throw new NotSupportedException("The stop path must not read the system proxy status.");

        public SystemProxyApplyResult Enable(string proxyServer, bool userConsent) =>
            throw new NotSupportedException("The stop path must never enable the system proxy.");

        public SystemProxyRestoreResult Disable()
        {
            DisableCount++;
            return new(SystemProxyRestoreOutcome.NothingToRestore, null, null, string.Empty);
        }
    }
}
