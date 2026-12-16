using System.Windows;
using System.Windows.Threading;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Theming;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;

namespace MultiLAN.Desktop;

/// <summary>
/// Application entry point. Wires the cross-platform view model to the WPF shell:
/// NIC inventory from Core, the default (unavailable) service connection — the Windows
/// service is Phase 4 — the shared localizer, and a Dispatcher-based update marshaller.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ThemeManager.Apply(AppTheme.Light);

        var inventory = new CoreNicInventory();
        var service = new UnavailableServiceConnection();
        Dispatcher dispatcher = Dispatcher;

        var viewModel = new DashboardViewModel(
            inventory,
            service,
            LocalizationProvider.Current,
            action => dispatcher.Invoke(action));

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
    }
}
