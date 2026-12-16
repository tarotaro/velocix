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
            action => dispatcher.Invoke(action));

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
        // Stop polling and release the connection before the process exits.
        _serviceConnection?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.OnExit(e);
    }
}