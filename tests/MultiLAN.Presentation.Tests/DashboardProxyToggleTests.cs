using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-31 GUI proxy toggle: enabling always goes through the confirmation callback (consent
/// is never assumed), failures surface as text instead of exceptions, and the toggle is
/// disabled whenever the service cannot honour it.
/// </summary>
public sealed class DashboardProxyToggleTests
{
    /// <summary>Records commands; returns scripted results and pushes the resulting snapshot.</summary>
    private sealed class FakeProxyService : IServiceConnection, IProxyControlConnection
    {
        private ServiceSnapshot _current;

        public FakeProxyService(IpcProxyState state = IpcProxyState.Disabled, bool supported = true)
            => _current = Snapshot(state, supported);

        public IpcProxyState StartState { get; set; } = IpcProxyState.Running;
        public void Connected() => Apply(IpcProxyState.Running).GetAwaiter().GetResult();

        public List<string> Commands { get; } = new();
        public List<int> StartPorts { get; } = new();
        public ProxyCommandResult? NextFailure { get; set; }

        /// <summary>
        /// VELO-291 review P2-2: when set, <see cref="StartProxyAsync"/> records the command and
        /// then does not complete until the test resolves this gate — holding the start's IPC
        /// response in flight so the tray stop's serialization can be proven deterministically.
        /// </summary>
        public TaskCompletionSource<ProxyCommandResult>? StartGate { get; set; }

        public ServiceSnapshot Current => _current;
        public event EventHandler<ServiceSnapshot>? SnapshotChanged;

        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        {
            Commands.Add("start");
            StartPorts.Add(port);
            if (StartGate is { } gate) return gate.Task; // hold the response open for the P2-2 test
            return Apply(StartState);
        }

        public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("stop");
            return Apply(IpcProxyState.Disabled);
        }

        private Task<ProxyCommandResult> Apply(IpcProxyState state)
        {
            if (NextFailure is { } failure) return Task.FromResult(failure);
            _current = Snapshot(state, true);
            SnapshotChanged?.Invoke(this, _current);
            return Task.FromResult(ProxyCommandResult.Ok(_current.Proxy!));
        }

        private static ServiceSnapshot Snapshot(IpcProxyState state, bool supported) => new()
        {
            Availability = ServiceAvailability.Connected,
            IsAccelerationActive = state == IpcProxyState.Running,
            Statistics = MockServiceConnection.SampleStatistics(),
            ProxyControlSupported = supported,
            Proxy = supported
                ? new IpcProxyStatusResult
                {
                    State = state,
                    Enabled = state != IpcProxyState.Disabled,
                    Port = 18080,
                    ListenEndPoint = state == IpcProxyState.Running ? "127.0.0.1:18080" : null,
                    Accepted = 3,
                    Accelerated = 2,
                    Direct = 1,
                }
                : null,
        };
    }

    private static DashboardViewModel Build(
        IServiceConnection service,
        Func<string, string, bool>? confirm,
        LocalizationManager? loc = null,
        ProxyControlGate? gate = null)
        => new(new MockNicInventory(), service, loc ?? new LocalizationManager(), confirm: confirm, gate: gate);

    [Fact]
    public async Task CombinedToggle_WaitsForListener_AndNeverReappliesAfterStop()
    {
        var store = new InMemorySystemProxyStore();
        var service = new FakeProxyService { StartState = IpcProxyState.WaitingForNics };
        var loc = new LocalizationManager();
        var browser = new BrowserAccelerationViewModel(
            new SystemProxyManagerControl(new SystemProxyManager(store, store)), loc,
            () => "127.0.0.1:18080");
        using var vm = new DashboardViewModel(new MockNicInventory(), service, loc,
            confirm: (_, _) => true, browserAcceleration: browser);
        await vm.ToggleProxyAsync();
        Assert.Equal(0, store.WriteCount);
        service.Connected();
        Assert.True(store.Current.ProxyEnabled);
        await vm.ToggleProxyAsync();
        await vm.ToggleProxyAsync();
        await vm.ToggleProxyAsync();
        service.Connected();
        Assert.False(store.Current.ProxyEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CombinedToggle_AppliesOnceAndRestoresEvenIfStopFails(bool failStop)
    {
        var original = WinInetProxySettings.Direct with { AutoDetect = true };
        var store = new InMemorySystemProxyStore(original);
        var service = new FakeProxyService();
        var loc = new LocalizationManager();
        var gate = new ProxyControlGate();
        var browser = new BrowserAccelerationViewModel(
            new SystemProxyManagerControl(new SystemProxyManager(store, store)), loc,
            () => "127.0.0.1:18080", isLocalProxyRunning: () => service.Current.Proxy!.Enabled, gate: gate);
        using var vm = new DashboardViewModel(new MockNicInventory(), service, loc,
            confirm: (_, _) => true, browserAcceleration: browser, gate: gate);
        await vm.ToggleProxyAsync();
        Assert.True(browser.IsManaged);
        Assert.True(store.Current.ProxyEnabled);
        Assert.False(store.Current.AutoDetect);
        Assert.Equal("127.0.0.1:18080", store.Current.ProxyServer);
        if (failStop) service.NextFailure = ProxyCommandResult.Fail("stop failed");
        await vm.ToggleProxyAsync();
        Assert.Equal(original, store.Current);
        Assert.False(browser.IsManaged);
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task Enable_AsksForConfirmation_ThenStartsOnDefaultPort()
    {
        var service = new FakeProxyService();
        string? shownMessage = null;
        using var vm = Build(service, (_, message) => { shownMessage = message; return true; });

        Assert.True(vm.CanToggleProxy);
        Assert.Equal("停止中", vm.ProxyStateText);
        Assert.Equal("プロキシを有効化", vm.ProxyToggleText);

        await vm.ToggleProxyAsync();

        Assert.Equal(new[] { "start" }, service.Commands);
        Assert.Equal(18080, Assert.Single(service.StartPorts));
        // The dialog states the loopback endpoint and the Windows proxy scope.
        Assert.Contains("127.0.0.1:18080", shownMessage);
        Assert.Contains("システムプロキシ", shownMessage);
        Assert.True(vm.IsProxyRunning);
        Assert.Equal("待受中", vm.ProxyStateText);
        Assert.Equal("127.0.0.1:18080", vm.ProxyEndpointText);
        Assert.Equal("プロキシを停止", vm.ProxyToggleText);
        Assert.Contains("受付 3", vm.ProxyCountersText);
        Assert.Equal(string.Empty, vm.ProxyMessage);
    }

    [Fact]
    public async Task Enable_Declined_SendsNothing()
    {
        var service = new FakeProxyService();
        using var vm = Build(service, (_, _) => false);

        await vm.ToggleProxyAsync();

        Assert.Empty(service.Commands);
        Assert.False(vm.IsProxyEnabled);
        Assert.Equal("プロキシの有効化をキャンセルしました。", vm.ProxyMessage);
    }

    [Fact]
    public async Task Enable_WithoutConfirmCallback_IsRefused()
    {
        var service = new FakeProxyService();
        using var vm = Build(service, confirm: null);

        await vm.ToggleProxyAsync();

        Assert.Empty(service.Commands);
        Assert.Contains("確認ダイアログ", vm.ProxyMessage);
    }

    [Fact]
    public async Task Disable_NeedsNoConfirmation()
    {
        var service = new FakeProxyService(IpcProxyState.Running);
        int asked = 0;
        using var vm = Build(service, (_, _) => { asked++; return true; });

        await vm.ToggleProxyAsync();

        Assert.Equal(new[] { "stop" }, service.Commands);
        Assert.Equal(0, asked);
        Assert.False(vm.IsProxyEnabled);
        Assert.Equal("—", vm.ProxyEndpointText);
    }

    [Fact]
    public async Task CommandFailure_IsShownAsText()
    {
        var service = new FakeProxyService
        {
            NextFailure = ProxyCommandResult.Fail("OperationFailed: cannot listen on loopback port 18080", IpcErrorCode.OperationFailed),
        };
        using var vm = Build(service, (_, _) => true, new LocalizationManager(AppLanguage.English));

        await vm.ToggleProxyAsync();

        Assert.Contains("Proxy command failed", vm.ProxyMessage);
        Assert.Contains("cannot listen", vm.ProxyMessage);
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.CanToggleProxy);
    }

    [Fact]
    public void UnsupportedService_DisablesToggle()
    {
        using var vm = Build(new FakeProxyService(supported: false), (_, _) => true);

        Assert.False(vm.CanToggleProxy);
        Assert.False(vm.ToggleProxyCommand.CanExecute(null));
        Assert.Equal("このサービスはプロキシ制御に未対応", vm.ProxyStateText);
    }

    [Fact]
    public void UnavailableService_DisablesToggle()
    {
        using var vm = Build(new UnavailableServiceConnection(), (_, _) => true);

        Assert.False(vm.CanToggleProxy);
        Assert.Equal("不明", vm.ProxyStateText);
    }

    [Fact]
    public void UsageHint_ExplainsWindowsProxySwitchAndRestore_InBothLanguages()
    {
        var loc = new LocalizationManager();
        using var vm = Build(new FakeProxyService(), (_, _) => true, loc);

        Assert.Contains("127.0.0.1:18080", vm.ProxyUsageHint);
        Assert.Contains("切り替え", vm.ProxyUsageHint);
        Assert.Contains("停止時に戻", vm.ProxyUsageHint);
        loc.Language = AppLanguage.English;
        Assert.Contains("Windows system proxy", vm.ProxyUsageHint);
        Assert.Contains("Stopping restores", vm.ProxyUsageHint);
    }

    /// <summary>
    /// VELO-291 review P2-2: counts WinINET restore attempts. GetStatus/Enable are tripwires —
    /// the stop-only coordinator must never call them (same contract as the coordinator tests).
    /// </summary>
    private sealed class FakeSystemProxy : ISystemProxyControl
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

    /// <summary>
    /// VELO-291 review P2-2: the dashboard start and the tray emergency stop share ONE
    /// <see cref="ProxyControlGate"/>. The test holds the start's IPC response in flight, then
    /// calls the coordinator's stop — the stop must NOT reach the service while the start is
    /// held; it must be applied right after the start completes, in order.
    /// </summary>
    [Fact]
    public async Task SharedGate_DashboardStartHeld_TrayStopIsAppliedRightAfter_BothCompletedInOrder()
    {
        var gate = new ProxyControlGate();
        var fake = new FakeProxyService { StartGate = new TaskCompletionSource<ProxyCommandResult>() };
        var vm = Build(fake, (_, _) => true, gate: gate);

        // 1. Start the dashboard toggle but hold its IPC response: the start is in flight,
        //    and it holds the shared gate.
        var startTask = vm.ToggleProxyAsync();

        // 2. While the start is held, the tray's emergency stop arrives. It queues on the
        //    gate instead of racing: nothing new reaches the service yet.
        var systemProxy = new FakeSystemProxy();
        ServiceSnapshot ConnectedWithProxy() => new()
        {
            Availability = ServiceAvailability.Connected,
            IsAccelerationActive = true,
            ProxyControlSupported = true,
            Proxy = new IpcProxyStatusResult { State = IpcProxyState.Running, Enabled = true, Port = 18080 },
        };
        var coordinator = new AccelerationStopCoordinator(ConnectedWithProxy, fake, systemProxy, gate);
        var stopTask = coordinator.StopAsync();

        await Task.Yield();
        Assert.Equal(new[] { "start" }, fake.Commands); // stop has NOT touched the service

        // 3. Release the held start response; both operations complete, stop applied after start.
        fake.StartGate!.SetResult(ProxyCommandResult.Ok(new IpcProxyStatusResult
        {
            State = IpcProxyState.Running,
            Enabled = true,
            Port = 18080,
            ListenEndPoint = "127.0.0.1:18080",
        }));
        await startTask;
        var stop = await stopTask;

        Assert.Equal(new[] { "start", "stop" }, fake.Commands);
        Assert.Equal(AccelerationStopServiceOutcome.Stopped, stop.ServiceStop);
        Assert.True(stop.Succeeded);
        Assert.Equal(SystemProxyRestoreOutcome.NothingToRestore, stop.Restore);
        Assert.Equal(1, systemProxy.DisableCount); // WinINET restore always attempted
    }

    /// <summary>
    /// VELO-291 review P2 (round 3, reworked): the gate is held by a DIFFERENT in-flight
    /// operation — NOT by the toggle's own IPC — so the pre-fix code (IsProxyBusy set only
    /// AFTER the gate was acquired, inside the gate body) left the double-click guard wide
    /// open for the whole wait. The first toggle must set busy synchronously BEFORE the gate
    /// wait; every click while the gate is still held (and still zero IPCs sent) must be
    /// rejected at the guard — exactly one confirmation and one start IPC in total.
    /// </summary>
    [Fact]
    public async Task ToggleProxyAsync_GateHeldByAnotherOperation_RepeatedClicks_SingleIpc()
    {
        var fake = new FakeProxyService(); // no held IPC of its own — the gate is held outside
        int confirmCount = 0;
        var gate = new ProxyControlGate();
        using var vm = Build(fake, (_, _) => { confirmCount++; return true; }, gate: gate);

        // 1. Hold the gate with a different operation: the first toggle can only queue.
        //    Nothing has reached the service yet.
        var release = new TaskCompletionSource();
        Task holder = gate.RunAsync(() => release.Task);

        // 2. First click: passes the guard, confirms, and marks busy BEFORE the gate wait —
        //    busy must already be set while the toggle merely waits for the outer holder.
        Task first = vm.ToggleProxyAsync();
        Assert.True(vm.IsProxyBusy);
        Assert.False(vm.CanToggleProxy); // the guard is already effective during the gate wait

        // 3. Spam clicks while the gate is still held and the IPC count is still 0: each one
        //    must be rejected at the guard synchronously — never confirmed, never queued.
        //    (Pre-fix: busy was unset, so every click passed the guard, re-ran the confirm
        //    and queued a duplicate start behind the holder.)
        Task[] spam = new Task[5];
        for (int i = 0; i < spam.Length; i++)
            spam[i] = vm.ToggleProxyAsync();
        foreach (Task s in spam)
            Assert.True(s.IsCompleted); // rejected at the guard — did not queue on the gate

        Assert.Equal(1, confirmCount); // only the first click ever reached the confirmation
        Assert.Empty(fake.Commands);   // still zero IPCs — the gate is held by the outer operation

        // 4. Release the outer holder; the first toggle now enters the gate and sends start.
        release.SetResult();
        await holder;
        await first;
        foreach (Task s in spam)
            await s; // already completed — awaited so nothing dangles past the test

        Assert.Equal(new[] { "start" }, fake.Commands); // exactly one IPC in total
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.CanToggleProxy);
    }
}
