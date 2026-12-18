using System.Windows;
using System.Windows.Threading;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Theming;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ThemeManager.Apply(AppTheme.Light);

        var inventory = new CoreNicInventory();
        var service = new IpcServiceConnection();
        _serviceConnection = service;
        Dispatcher dispatcher = Dispatcher;

        var viewModel = new DashboardViewModel(
            inventory,
            service,
            LocalizationProvider.Current,
            action => dispatcher.Invoke(action),
            proxyControl: service,
            // VELO-31: enabling the service-hosted proxy always requires explicit consent.
            confirm: (title, message) => MessageBox.Show(
                message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);

        var window = new MainWindow { DataContext = viewModel };
        window.Show();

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

    protected override void OnExit(ExitEventArgs e)
    {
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