using System.Windows;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Theming;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.ViewModels;
using WinForms = System.Windows.Forms;

namespace MultiLAN.Desktop;

/// <summary>
/// WPF shell window. Theme and language are view-level concerns (kept out of the view
/// model); VELO-54 adds the tray presence: closing the window hides it to the tray,
/// and the tray menu carries the one-click enable / stop / restore / diagnostics actions
/// (issue requirement). Exit happens ONLY from the tray menu, and when the Windows
/// system proxy is still applied the user is asked to restore the original settings first.
/// </summary>
public partial class MainWindow : Window
{
    private readonly DashboardViewModel _viewModel;
    private readonly LocalizationManager _loc = LocalizationProvider.Current;

    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ContextMenuStrip? _trayMenu;
    private bool _trayBalloonShown;
    private bool _exiting;

    /// <summary>Design-time constructor for the XAML designer (runtime always passes the real VM).</summary>
    public MainWindow()
        : this(new DesignDashboardViewModel())
    {
    }

    public MainWindow(DashboardViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;

        // VELO-54 tray: no .ico ships with the repo yet, so the generic application icon
        // is used (documented in docs/BROWSER_PROXY.md). Rebuild the menu on every open
        // so labels/enabled states always reflect the CURRENT view-model state.
        _trayMenu = new WinForms.ContextMenuStrip();
        _trayMenu.Opening += (_, _) => RebuildTrayMenu();
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "VELOCIX",
            Visible = true,
            ContextMenuStrip = _trayMenu,
        };
        _trayIcon.DoubleClick += (_, _) => OpenFromTray();
    }

    // Theme and language are view-level concerns; toggling them here keeps the view model free
    // of WPF/UI policy.
    private void OnToggleTheme(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        LocalizationManager loc = LocalizationProvider.Current;
        loc.Language = loc.Language == AppLanguage.Japanese ? AppLanguage.English : AppLanguage.Japanese;
    }

    // ---- VELO-54: hide to tray, exit only from the tray ---------------------------------

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal; // never leave it "minimized" in the taskbar
            HideToTray();
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting)
        {
            // X hides to tray; the ONLY exit path is the tray menu (which offers to
            // restore the system proxy first — never leave browsers pointing at a
            // dead port without asking).
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnClosing(e);
    }

    private void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
        if (_trayIcon is not null && !_trayBalloonShown)
        {
            _trayBalloonShown = true;
            _trayIcon.ShowBalloonTip(3000, "VELOCIX", _loc.Get("Tray.Hidden"), WinForms.ToolTipIcon.Info);
        }
    }

    private void OpenFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void OnTrayExit(object? sender, EventArgs e)
    {
        try
        {
            // VELO-54: exiting with the system proxy still applied would leave Chrome/Edge
            // pointing at a port nothing listens on (once the GUI stops polling, the
            // service-lost auto-restore is gone too). Offer to restore first; "No" keeps
            // the settings (the user can restore later from the GUI or tray — documented).
            if (_viewModel.IsSystemProxyApplied || _viewModel.HasSystemProxyMismatchedBackup)
            {
                bool restore = MessageBox.Show(
                    _loc.Get("Tray.ExitConfirmMessage"), _loc.Get("Tray.ExitConfirmTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (restore)
                    await _viewModel.RestoreSystemProxyAsync();
            }
        }
        finally
        {
            _exiting = true;
            if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
            _trayMenu?.Dispose();
            _trayMenu = null;
            Close();
            Application.Current?.Shutdown();
        }
    }

    /// <summary>Rebuilds the tray menu from the current view-model state (called on every open).</summary>
    private void RebuildTrayMenu()
    {
        if (_trayMenu is null) return;
        _trayMenu.Items.Clear();

        string onOff(bool on) => on ? _loc.Get("Tray.On") : _loc.Get("Tray.Off");

        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem("VELOCIX") { Enabled = false, Font = new System.Drawing.Font(System.Drawing.FontFamily.GenericSansSerif, 9f, System.Drawing.FontStyle.Bold) });
        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem(
            _loc.Get("Tray.Acceleration") + ": " + onOff(_viewModel.IsAccelerationActive)) { Enabled = false });
        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem(
            _loc.Get("Tray.SystemProxy") + ": " + onOff(_viewModel.IsSystemProxyApplied)) { Enabled = false });
        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

        // One-click enable (consent + conflict-checked in the VM); the same item restores
        // when the proxy is already applied (the VM's toggle text says which).
        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem(_loc.Get("Tray.Enable"))
        {
            Command = _viewModel.ToggleSystemProxyCommand,
        });
        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem(_loc.Get("Tray.Stop"))
        {
            Command = _viewModel.ToggleProxyCommand,
        });
        _trayMenu.Items.Add(new WinForms.ToolStripMenuItem(_loc.Get("Tray.Restore"))
        {
            Command = _viewModel.RestoreSystemProxyCommand,
        });
        var diagnosticsItem = new WinForms.ToolStripMenuItem(_loc.Get("Tray.Diagnostics"))
        {
            Enabled = _viewModel.HasSystemProxy,
        };
        diagnosticsItem.Click += (_, _) => MessageBox.Show(
            _viewModel.BuildSystemProxyDiagnostics(), _loc.Get("Diagnostics.Title"),
            MessageBoxButton.OK, MessageBoxImage.Information);
        _trayMenu.Items.Add(diagnosticsItem);
        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

        var openItem = new WinForms.ToolStripMenuItem(_loc.Get("Tray.Open"));
        openItem.Click += (_, _) => OpenFromTray();
        _trayMenu.Items.Add(openItem);

        var exitItem = new WinForms.ToolStripMenuItem(_loc.Get("Tray.Exit"));
        exitItem.Click += OnTrayExit;
        _trayMenu.Items.Add(exitItem);
    }
}
