using System.Windows;
using System.Windows.Threading;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.SystemProxy;
using MultiLAN.Desktop.Theming;
using MultiLAN.Desktop.Tray;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.Settings;
using MultiLAN.Presentation.ViewModels;

namespace MultiLAN.Desktop;

/// <summary>
/// Application entry point. Wires the cross-platform view model to the WPF shell:
/// NIC inventory from Core, the Phase 4 IPC service connection (the dashboard binds
/// to <see cref="IServiceConnection"/> and updates itself when snapshots arrive),
/// the shared localizer, and a Dispatcher-based update marshaller.
///
/// If the MultiLAN service is not running the connection explicitly reports
/// Unavailable and the GUI keeps working (no crash, no fabricated data) — see the
/// error contract in docs/adr/0004-service-host-and-ipc.md.
/// </summary>
public partial class App : Application
{
    private IpcServiceConnection? _serviceConnection;
    private ISystemProxyControl? _systemProxyControl;
    private VelocixTrayIcon? _trayIcon;
    private MiniMonitorController? _miniMonitor;
    private DispatcherTimer? _proxyWatchdog;
    private int _proxyDownTicks;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Safety nets: restore the user's WinINET proxy on crash, logoff and shutdown.
        DispatcherUnhandledException += (_, _) => RestoreSystemProxyBestEffort();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreSystemProxyBestEffort();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreSystemProxyBestEffort();
        SessionEnding += (_, _) => RestoreSystemProxyBestEffort();

        var settings = new GuiSettingsSession(new JsonFileGuiSettingsStore(JsonFileGuiSettingsStore.DefaultPath()));
        LocalizationProvider.Current.Language = settings.Current.Language;

        ThemeManager.Apply(AppTheme.Light);

        var inventory = new CoreNicInventory();
        var service = new IpcServiceConnection();
        _serviceConnection = service;
        Dispatcher dispatcher = Dispatcher;

        Func<string, string, bool> confirm = (title, message) => MessageBox.Show(
            message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        // VELO-56: browser acceleration over the real per-user WinINET store and a durable
        // on-disk backup (crash-recoverable). The DashboardViewModel points the Windows proxy at
        // the loopback proxy endpoint it is configured for.
        var systemProxyManager = new SystemProxyManager(
            new WinInetSystemProxyStore(),
            new JsonFileSystemProxyBackupStore(JsonFileSystemProxyBackupStore.DefaultPath()));
        var systemProxyControl = new SystemProxyManagerControl(systemProxyManager);
        _systemProxyControl = systemProxyControl;

        // VELO-291 review P2-2: ONE shared gate for every GUI proxy-control operation — the
        // dashboard's enable/disable toggle and the tray's stop-only coordinator. A start and
        // a stop can never be in flight at the same time; a stop queued behind a running
        // dashboard start is applied right after it finishes.
        var proxyControlGate = new ProxyControlGate();

        DashboardViewModel viewModel = null!;
        var browserAcceleration = new BrowserAccelerationViewModel(
            systemProxyControl,
            LocalizationProvider.Current,
            proxyEndpointProvider: () => $"127.0.0.1:{(viewModel?.ProxyPort ?? LocalProxyOptions.DefaultPort)}",
            confirm: confirm,
            // VELO-56 review M1: only enable the Windows proxy integration while the VELOCIX
            // loopback proxy is actually listening — never point browsers at a dead endpoint.
            isLocalProxyRunning: () => service.Current.Proxy is { State: MultiLAN.Core.Ipc.IpcProxyState.Running },
            dispatch: action => dispatcher.Invoke(action),
            // VELO-291 review P2 (round 2): share the SAME gate as the dashboard toggle and the
            // tray stop coordinator, so a browser-acceleration apply is ordered against a tray
            // stop and skips itself when a stop is announced while the apply waits.
            gate: proxyControlGate);

        viewModel = new DashboardViewModel(
            inventory,
            service,
            LocalizationProvider.Current,
            action => dispatcher.Invoke(action),
            proxyControl: service,
            // VELO-31: enabling the service-hosted proxy always requires explicit consent.
            confirm: confirm,
            browserAcceleration: browserAcceleration,
            settings: settings,
            applyUpdateInterval: interval => service.PollInterval = interval,
            pickExecutable: PickExecutable,
            defer: action => dispatcher.BeginInvoke(DispatcherPriority.Background, action),
            startupRegistration: WindowsGuiStartupRegistration.Create(),
            // VELO-291 review P2-2: shared with the tray's stop-only coordinator below.
            gate: proxyControlGate);

        // VELO-241 crash recovery: a previous run that crashed (or was killed / lost power) may
        // have left the Windows proxy pointing at a loopback proxy nobody listens on, which cuts
        // off the internet. The service proxy is always disabled after a start, so any persisted
        // backup at this point is stale: restore the original configuration immediately.
        RestoreSystemProxyBestEffort();
        browserAcceleration.RefreshStatus();

        var window = new MainWindow { DataContext = viewModel };
        window.Activated += (_, _) => viewModel.Settings.RefreshStartupRegistration();
        // The mini monitor must not keep the process alive after the main window has closed.
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();

        // VELO-56 tray residency: keep running in the notification area so acceleration stays
        // active while the window is closed; "Exit" from the tray is the only real shutdown path.
        // VELO-291: the tray's "stop acceleration" goes through one stop-only coordinator: it
        // stops the service-hosted loopback proxy via the existing stop IPC path (never the start
        // path) and restores the Windows proxy — the same two steps the dashboard performs.
        var trayStopCoordinator = new AccelerationStopCoordinator(
            () => service.Current, service, systemProxyControl, proxyControlGate);
        _trayIcon = new VelocixTrayIcon(window, trayStopCoordinator, LocalizationProvider.Current, viewModel.MiniMonitor);
        _miniMonitor = new MiniMonitorController(viewModel, _trayIcon.ShowWindow);

        // Watchdog: if VELOCIX manages the Windows proxy but the loopback proxy is no longer
        // running (service crashed/stopped/proxy disabled) for ~15 s, restore the original
        // settings so the browser is never left pointing at a dead endpoint.
        _proxyWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _proxyWatchdog.Tick += (_, _) =>
        {
            try
            {
                bool running = service.Current.Proxy is { State: MultiLAN.Core.Ipc.IpcProxyState.Running };
                browserAcceleration.RefreshStatus();
                if (running || !browserAcceleration.IsManaged)
                {
                    _proxyDownTicks = 0;
                    return;
                }
                if (++_proxyDownTicks >= 3)
                {
                    _proxyDownTicks = 0;
                    browserAcceleration.RestoreOnStop();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiLAN] proxy watchdog failed: {ex.Message}");
            }
        };
        _proxyWatchdog.Start();

        // Connect + keep refreshing in the background. IpcServiceConnection maps every
        // service-side failure onto an explicit snapshot (Unavailable/Error), so this
        // fire-and-forget kick can never crash startup or the dispatcher; only an
        // unexpected bug would, and that is logged rather than swallowed silently.
        _ = Task.Run(async () =>
        {
            try
            {
                await service.ConnectAsync();
                service.StartPolling();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiLAN] service connection failed: {ex.Message}");
            }
        });
    }

    private static string? PickExecutable()
    {
        ExecutableDialogText text = ExecutableDialogText.For(LocalizationProvider.Current);
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = text.Title, Filter = text.Filter, CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>
    /// Restores the original WinINET proxy if VELOCIX is managing it. Synchronous, best-effort,
    /// never throws (the manager reports outcomes rather than raising). On a failed restore the
    /// backup is kept so the next start retries.
    /// </summary>
    private void RestoreSystemProxyBestEffort()
    {
        try
        {
            if (_systemProxyControl is { } control && control.GetStatus().ManagedByVelocix)
                control.Disable();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MultiLAN] system-proxy restore failed: {ex.Message}");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _proxyWatchdog?.Stop();
        RestoreSystemProxyBestEffort();

        _miniMonitor?.Dispose();
        _trayIcon?.Dispose();

        // Best effort, NON-blocking: the polling thread may be parked in a
        // synchronous Dispatcher.Invoke that can no longer complete while the
        // UI thread is shutting down, so waiting for it here would deadlock
        // the exit. There is nothing needing deterministic disposal (the
        // transport opens short-lived pipes per request) and process exit
        // reclaims everything on background threads.
        _ = _serviceConnection?.StopPollingAsync() ?? Task.CompletedTask;
        base.OnExit(e);
    }
}