using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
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
        Func<bool>? isLocalProxyRunning = null)
    {
        var store = new InMemorySystemProxyStore(initial ?? WinInetProxySettings.Direct);
        var control = new SystemProxyManagerControl(new SystemProxyManager(store, store));
        var loc = new LocalizationManager(language);
        var vm = new BrowserAccelerationViewModel(control, loc, () => Endpoint, confirm ?? ((_, _) => true), isLocalProxyRunning);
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
}
