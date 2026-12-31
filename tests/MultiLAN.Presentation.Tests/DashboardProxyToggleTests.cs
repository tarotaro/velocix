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
            return Apply(IpcProxyState.Running);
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
        // The dialog states the loopback endpoint and the no-Windows-setting invariant.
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
    public void UsageHint_StatesNoWindowsSettingChange_InBothLanguages()
    {
        var loc = new LocalizationManager();
        using var vm = Build(new FakeProxyService(), (_, _) => true, loc);

        Assert.Contains("127.0.0.1:18080", vm.ProxyUsageHint);
        Assert.Contains("変更しません", vm.ProxyUsageHint);
        loc.Language = AppLanguage.English;
        Assert.Contains("No Windows proxy", vm.ProxyUsageHint);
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
    /// VELO-291 review P2 (round 2): IsProxyBusy is set BEFORE the gate acquisition, so the
    /// double-click guard (CanToggleProxy) is already effective while a toggle waits on the
    /// gate. Repeated clicks during the wait must be rejected at the guard — never queued as
    /// duplicate same-direction IPC.
    /// </summary>
    [Fact]
    public async Task ToggleProxyAsync_RepeatedClicksWhileGateHeld_SingleIpc()
    {
        var fake = new FakeProxyService { StartGate = new TaskCompletionSource<ProxyCommandResult>() };
        int confirmCount = 0;
        using var vm = Build(fake, (_, _) => { confirmCount++; return true; }, gate: new ProxyControlGate());

        // 1. First click: passes the guard, marks busy BEFORE the gate, then waits inside the
        //    gate on the held start response.
        Task first = vm.ToggleProxyAsync();
        await Task.Yield(); // let the first toggle reach the gate and its held IPC

        Assert.True(vm.IsProxyBusy);
        Assert.False(vm.CanToggleProxy); // the guard is already effective during the gate wait

        // 2. Repeated clicks while the first toggle is pending: all rejected by the guard —
        //    no second gate queueing, no second confirmation, no second IPC.
        await vm.ToggleProxyAsync();
        await vm.ToggleProxyAsync();

        Assert.Equal(1, confirmCount);
        Assert.Equal(new[] { "start" }, fake.Commands);

        // 3. Release the held response; the first toggle completes and clears busy.
        fake.StartGate!.SetResult(ProxyCommandResult.Ok(new IpcProxyStatusResult
        {
            State = IpcProxyState.Running,
            Enabled = true,
            Port = 18080,
            ListenEndPoint = "127.0.0.1:18080",
        }));
        await first;

        Assert.Equal(new[] { "start" }, fake.Commands); // still exactly one IPC in total
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.CanToggleProxy);
    }
}
