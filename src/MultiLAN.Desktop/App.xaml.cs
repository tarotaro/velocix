using System.Windows;
using System.Windows.Threading;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.SystemProxy;
using MultiLAN.Desktop.Theming;
using MultiLAN.Desktop.Tray;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        DashboardViewModel viewModel = null!;
        var browserAcceleration = new BrowserAccelerationViewModel(
            systemProxyControl,
            LocalizationProvider.Current,
            proxyEndpointProvider: () => $"127.0.0.1:{(viewModel?.ProxyPort ?? LocalProxyOptions.DefaultPort)}",
            confirm: confirm,
            // VELO-56 review M1: only enable the Windows proxy integration while the VELOCIX
            // loopback proxy is actually listening — never point browsers at a dead endpoint.
            isLocalProxyRunning: () => service.Current.Proxy is { State: MultiLAN.Core.Ipc.IpcProxyState.Running },
            dispatch: action => dispatcher.Invoke(action));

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
            defer: action => dispatcher.BeginInvoke(DispatcherPriority.Background, action));

        var window = new MainWindow { DataContext = viewModel };
        // The mini monitor must not keep the process alive after the main window has closed.
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();

        // VELO-56 tray residency: keep running in the notification area so acceleration stays
        // active while the window is closed; "Exit" from the tray is the only real shutdown path.
        _trayIcon = new VelocixTrayIcon(window, systemProxyControl, LocalizationProvider.Current, viewModel.MiniMonitor);
        _miniMonitor = new MiniMonitorController(viewModel, _trayIcon.ShowWindow);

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
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "*.exe|*.exe", CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // VELO-56 restore hook: if browser acceleration is still managing the Windows proxy when
        // the app exits, restore the user's original configuration so a stopped VELOCIX never
        // leaves the browser pointed at a loopback proxy that is no longer listening. This is a
        // synchronous, best-effort WinINET call (never throws; outcome is reported, not raised)
        // and must complete before exit, so it runs inline rather than on a background thread.
        try
        {
            if (_systemProxyControl is { } control && control.GetStatus().ManagedByVelocix)
                control.Disable();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MultiLAN] system-proxy restore on exit failed: {ex.Message}");
        }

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