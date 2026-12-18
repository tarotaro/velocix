using MultiLAN.Core.Ipc;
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

        public ServiceSnapshot Current => _current;
        public event EventHandler<ServiceSnapshot>? SnapshotChanged;

        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        {
            Commands.Add("start");
            StartPorts.Add(port);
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

    private static DashboardViewModel Build(IServiceConnection service, Func<string, string, bool>? confirm, LocalizationManager? loc = null)
        => new(new MockNicInventory(), service, loc ?? new LocalizationManager(), confirm: confirm);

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
}
