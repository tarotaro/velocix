using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using MultiLAN.SystemProxy;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-54 one-click system-proxy view-model behaviour: consent is never assumed, conflicts
/// are shown (with current values) BEFORE any dialog, the service proxy is started
/// automatically so the browser path works after the click, stopping acceleration restores
/// the Windows settings, a stopped service auto-restores after a debounce, and startup
/// recovery offers to clean up a previous session — without ever overwriting user changes.
/// </summary>
public sealed class DashboardSystemProxyTests
{
    /// <summary>Records commands; serves a scripted proxy state and can push new snapshots.</summary>
    private sealed class FakeService : IServiceConnection, IProxyControlConnection
    {
        private ServiceSnapshot _current;

        public FakeService(ServiceAvailability availability = ServiceAvailability.Connected,
            IpcProxyState proxyState = IpcProxyState.Disabled, bool supported = true)
            => _current = Snapshot(availability, proxyState, supported);

        public List<string> Commands { get; } = new();
        public ProxyCommandResult? NextFailure { get; set; }

        public ServiceSnapshot Current => _current;
        public event EventHandler<ServiceSnapshot>? SnapshotChanged;

        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        {
            Commands.Add("start");
            return Apply(IpcProxyState.Running);
        }

        public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("stop");
            return Apply(IpcProxyState.Disabled);
        }

        public void PushUnavailability(string? detail = "service stopped")
            => Push(ServiceSnapshot.Unavailable(detail));

        public void Push(ServiceSnapshot snapshot)
        {
            _current = snapshot;
            SnapshotChanged?.Invoke(this, _current);
        }

        private Task<ProxyCommandResult> Apply(IpcProxyState state)
        {
            if (NextFailure is { } failure) return Task.FromResult(failure);
            Push(Snapshot(ServiceAvailability.Connected, state, true));
            return Task.FromResult(ProxyCommandResult.Ok(_current.Proxy!));
        }

        private static ServiceSnapshot Snapshot(ServiceAvailability availability, IpcProxyState state, bool supported) => new()
        {
            Availability = availability,
            IsAccelerationActive = state == IpcProxyState.Running,
            Statistics = availability == ServiceAvailability.Connected ? MockServiceConnection.SampleStatistics() : null,
            ProxyControlSupported = supported,
            Proxy = supported
                ? new IpcProxyStatusResult
                {
                    State = state,
                    Enabled = state != IpcProxyState.Disabled,
                    Port = 18080,
                    ListenEndPoint = state == IpcProxyState.Running ? "127.0.0.1:18080" : null,
                }
                : null,
        };
    }

    /// <summary>A system proxy already applied on 127.0.0.1:18080 over the clean baseline.</summary>
    private static MockSystemProxyService AppliedProxy()
    {
        var proxy = new MockSystemProxyService();
        proxy.WithValues(proxyEnable: 0, proxyOverride: "*.local");
        SystemProxyApplyResult result = proxy.Apply(18080);
        Assert.True(result.IsSuccess);
        return proxy;
    }

    private static DashboardViewModel Build(
        IServiceConnection service,
        Func<string, string, bool>? confirm,
        ISystemProxyService? systemProxy,
        LocalizationManager? loc = null,
        int threshold = 3)
        => new(new MockNicInventory(), service, loc ?? new LocalizationManager(),
            confirm: confirm, systemProxy: systemProxy, serviceLostRestoreThreshold: threshold);

    // ---- Enable: consent + one-click completeness -----------------------------------------

    [Fact]
    public async Task Enable_CleanState_ConsentWithScope_AppliesAndStartsServiceProxy()
    {
        var service = new FakeService(proxyState: IpcProxyState.Disabled); // not listening yet
        using var proxy = new MockSystemProxyService();
        proxy.WithValues(proxyEnable: 0, proxyOverride: "*.local");

        string? shownTitle = null, shownMessage = null;
        using var vm = Build(service, (title, message) => { shownTitle = title; shownMessage = message; return true; }, proxy);

        Assert.Equal("システムプロキシを有効化（ワンクリック）", vm.SystemProxyToggleText);
        await vm.ToggleSystemProxyAsync();

        // The consent dialog explains scope, changes and restore behaviour (issue requirement).
        Assert.Equal("Windows システムプロキシの有効化（ワンクリック）", shownTitle);
        Assert.Contains("127.0.0.1:18080", shownMessage);
        Assert.Contains("Chrome", shownMessage);
        Assert.Contains("Tailscale", shownMessage);
        Assert.Contains("QUIC", shownMessage);
        Assert.Contains("復元", shownMessage);

        // One-click completeness: the service proxy was started so the port actually listens,
        // then the WinINET proxy was applied.
        Assert.Equal(new[] { "start" }, service.Commands);
        Assert.True(vm.IsSystemProxyApplied);
        Assert.Equal("適用済み（127.0.0.1:18080 経由）", vm.SystemProxyStateText);
        Assert.Equal("元の設定に戻す", vm.SystemProxyToggleText);
        Assert.Equal(string.Empty, vm.SystemProxyMessage);
        Assert.Equal(string.Empty, vm.SystemProxyWarningText); // service is serving
    }

    [Fact]
    public async Task Enable_WithoutConfirmCallback_IsRefused_NothingChanged()
    {
        var service = new FakeService();
        using var proxy = AppliedProxyless();
        using var vm = Build(service, confirm: null, proxy);

        await vm.ToggleSystemProxyAsync();

        Assert.Empty(service.Commands);
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Contains("確認ダイアログ", vm.SystemProxyMessage);
    }

    [Fact]
    public async Task Enable_Declined_SendsNothing()
    {
        var service = new FakeService();
        using var proxy = AppliedProxyless();
        using var vm = Build(service, (_, _) => false, proxy);

        await vm.ToggleSystemProxyAsync();

        Assert.Empty(service.Commands);
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Equal("システムプロキシの有効化をキャンセルしました。", vm.SystemProxyMessage);
    }

    [Fact]
    public async Task Enable_ExistingProxy_ShowsConflictBeforeAnyDialog_AndChangesNothing()
    {
        var service = new FakeService();
        using var proxy = new MockSystemProxyService();
        proxy.WithValues(proxyEnable: 1, proxyServer: "user:secret@proxy.corp:8080", proxyOverride: "*.local");

        int asked = 0;
        using var vm = Build(service, (_, _) => { asked++; return true; }, proxy);

        await vm.ToggleSystemProxyAsync();

        // Conflict is reported with the CURRENT (masked) values; consent is never asked for
        // an action that will be refused.
        Assert.Equal(0, asked);
        Assert.Empty(service.Commands);
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Contains("既にプロキシが設定されています", vm.SystemProxyMessage);
        Assert.Contains("proxy.corp:8080", vm.SystemProxyConflictText);
        Assert.DoesNotContain("secret", vm.SystemProxyConflictText);
        // The state line surfaces the conflict too (issue: "stop safely with current values shown").
        Assert.Equal("適用できません（競合を検出）", vm.SystemProxyStateText);
    }

    [Fact]
    public async Task Enable_ServiceUnavailable_RefusesBeforeTouchingAnySetting()
    {
        var service = new FakeService(availability: ServiceAvailability.Unavailable);
        using var proxy = AppliedProxyless();
        using var vm = Build(service, (_, _) => true, proxy);

        await vm.ToggleSystemProxyAsync();

        // Consent was given, but the service cannot serve the port — refuse rather than point
        // the browser at a dead loopback port.
        Assert.Contains("サービスが実行されていない", vm.SystemProxyMessage);
        Assert.False(vm.IsSystemProxyApplied);
        Assert.False(File.Exists(proxy.BackupFilePath));
    }

    [Fact]
    public async Task Enable_ServiceProxyStartFailure_RefusesBeforeTouchingAnySetting()
    {
        var service = new FakeService { NextFailure = ProxyCommandResult.Fail("port in use") };
        using var proxy = AppliedProxyless();
        using var vm = Build(service, (_, _) => true, proxy);

        await vm.ToggleSystemProxyAsync();

        Assert.Contains("port in use", vm.SystemProxyMessage);
        Assert.False(vm.IsSystemProxyApplied);
        Assert.False(File.Exists(proxy.BackupFilePath));
    }

    // ---- Restore / stop --------------------------------------------------------------------

    [Fact]
    public async Task Restore_Applied_RestoresWithoutConsentDialog()
    {
        var service = new FakeService(proxyState: IpcProxyState.Running);
        using var proxy = AppliedProxy();
        int asked = 0;
        using var vm = Build(service, (_, _) => { asked++; return true; }, proxy);

        vm.RefreshSystemProxyStatus();
        Assert.True(vm.IsSystemProxyApplied);

        await vm.ToggleSystemProxyAsync(); // button is now "元の設定に戻す"

        Assert.Equal(0, asked); // recovery must not be blocked by a dialog
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Equal("未適用", vm.SystemProxyStateText);
        Assert.Equal(string.Empty, vm.SystemProxyMessage);
    }

    [Fact]
    public async Task StopAcceleration_AlsoRestoresSystemProxy()
    {
        var service = new FakeService(proxyState: IpcProxyState.Running);
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => true, proxy);
        vm.RefreshSystemProxyStatus();
        Assert.True(vm.IsSystemProxyApplied);

        await vm.ToggleProxyAsync(); // existing "プロキシを停止" toggle

        Assert.Equal(new[] { "stop" }, service.Commands);
        // The Windows settings are restored too — never leave the browser pointing at a
        // stopped proxy (issue: exact restore on stop).
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Equal("高速化を停止し、元のプロキシ設定に戻しました。", vm.ProxyMessage);
    }

    [Fact]
    public async Task StopAcceleration_FailedStop_LeavesSystemProxyApplied()
    {
        var service = new FakeService(proxyState: IpcProxyState.Running) { NextFailure = ProxyCommandResult.Fail("boom") };
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => true, proxy);
        vm.RefreshSystemProxyStatus();

        await vm.ToggleProxyAsync();

        Assert.True(vm.IsSystemProxyApplied); // consistency: stop failed, settings untouched
        Assert.Contains("boom", vm.ProxyMessage);
    }

    // ---- Service-lost auto-restore (debounced) ----------------------------------------------

    [Fact]
    public void ServiceLost_AutoRestoresOnlyAfterThresholdConsecutiveSnapshots()
    {
        var service = new FakeService(proxyState: IpcProxyState.Running);
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => true, proxy, threshold: 3);
        vm.RefreshSystemProxyStatus();

        service.PushUnavailability();
        service.PushUnavailability();
        Assert.True(vm.IsSystemProxyApplied); // debounce: not yet

        service.PushUnavailability(); // 3rd consecutive → auto-restore
        Assert.False(vm.IsSystemProxyApplied);
        Assert.Equal("サービスの停止を検出したため、元のプロキシ設定に戻しました。", vm.SystemProxyMessage);

        // A connected snapshot again does not re-trigger anything (already restored).
        service.Push(MockServiceConnection.SampleConnected());
        Assert.False(vm.IsSystemProxyApplied);
    }

    [Fact]
    public void ServiceConnectedButProxyNotListening_WarnsWithoutAutoRestoring()
    {
        var service = new FakeService(proxyState: IpcProxyState.WaitingForNics);
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => true, proxy);
        vm.RefreshSystemProxyStatus();

        // Transient/recoverable state: warn (browser path is broken) but do NOT overwrite the
        // user's applied settings automatically.
        Assert.True(vm.IsSystemProxyApplied);
        Assert.Contains("受け付けていません", vm.SystemProxyWarningText);
    }

    // ---- Startup recovery --------------------------------------------------------------------

    [Fact]
    public async Task Startup_AppliedFromPreviousSession_OffersRestore()
    {
        var service = new FakeService(proxyState: IpcProxyState.Disabled);
        using var proxy = AppliedProxy(); // "previous session" left it applied
        string? shownTitle = null;
        using var vm = Build(service, (title, _) => { shownTitle = title; return true; }, proxy);

        await vm.HandleStartupSystemProxyAsync();

        Assert.Equal("システムプロキシが適用されたままです", shownTitle);
        Assert.False(vm.IsSystemProxyApplied); // user agreed → restored
        Assert.Equal(string.Empty, vm.SystemProxyMessage);
    }

    [Fact]
    public async Task Startup_AppliedFromPreviousSession_DeclinedKeepsItApplied()
    {
        var service = new FakeService(proxyState: IpcProxyState.Disabled);
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => false, proxy);

        await vm.HandleStartupSystemProxyAsync();

        Assert.True(vm.IsSystemProxyApplied); // keep: the user may want acceleration on restart
    }

    [Fact]
    public async Task Startup_MismatchedBackup_WarnsWithoutOverwritingUserSettings()
    {
        var service = new FakeService();
        using var proxy = AppliedProxy();
        // The user set their own proxy while VELOCIX was closed.
        proxy.Store.WithValues(proxyEnable: 1, proxyServer: "my-own-proxy:3128");

        using var vm = Build(service, (_, _) => true, proxy);
        await vm.HandleStartupSystemProxyAsync();

        Assert.True(vm.HasSystemProxyMismatchedBackup);
        Assert.Contains("外部で変更されました", vm.SystemProxyMessage);
        // Never overwrite: the user's own values are still live.
        Assert.Equal("my-own-proxy:3128", proxy.Store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
    }

    // ---- Diagnostics ---------------------------------------------------------------------------

    [Fact]
    public void Diagnostics_ContainsStateValuesPathsAndPolicy()
    {
        var service = new FakeService(proxyState: IpcProxyState.Running);
        using var proxy = AppliedProxy();
        using var vm = Build(service, (_, _) => true, proxy);
        vm.RefreshSystemProxyStatus();

        string text = vm.BuildSystemProxyDiagnostics();

        Assert.Contains("適用済み", text);
        Assert.Contains("現在の設定", text);
        Assert.Contains("組織ポリシー", text);
        Assert.Contains("検出されませんでした", text);
        Assert.Contains(proxy.BackupFilePath, text);
        Assert.Contains(proxy.LogFilePath, text);
    }

    [Fact]
    public void NoSystemProxyChannel_FeatureIsHidden()
    {
        var service = new FakeService();
        using var vm = Build(service, (_, _) => true, systemProxy: null);

        Assert.False(vm.HasSystemProxy);
        Assert.False(vm.CanToggleSystemProxy);
        Assert.Equal("この環境ではシステムプロキシ制御を利用できません", vm.SystemProxyStateText);
    }

    private static MockSystemProxyService AppliedProxyless()
    {
        var proxy = new MockSystemProxyService();
        proxy.WithValues(proxyEnable: 0, proxyOverride: "*.local");
        return proxy;
    }
}
