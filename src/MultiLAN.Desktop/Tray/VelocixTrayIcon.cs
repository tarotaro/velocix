using System.ComponentModel;
using System.Drawing;
using System.Windows;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using WinForms = System.Windows.Forms;

namespace MultiLAN.Desktop.Tray;

/// <summary>
/// System-tray residency for VELOCIX (VELO-56): the app keeps running in the notification area so
/// browser acceleration stays active while the main window is closed. Closing the window hides it
/// to the tray; "Exit" from the tray menu is the only path that actually shuts the app down (and
/// the app's exit restore hook then returns the Windows proxy to its original state).
///
/// WPF has no native tray icon, so this uses <see cref="WinForms.NotifyIcon"/>. It is a thin view
/// adapter: all proxy logic lives in <see cref="ISystemProxyControl"/> / Core. The "stop
/// acceleration" menu item calls restore directly so the user can return their proxy to normal
/// without reopening the window.
///
/// Honest boundary: like the WinINET P/Invoke, the tray's runtime behaviour has not been verified
/// on a Windows machine yet — it compiles against the Windows Desktop reference assemblies and is
/// wired here, but the real-machine tray/minimize/restore acceptance is listed in the VELO-56
/// runbook.
/// </summary>
public sealed class VelocixTrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly Window _window;
    private readonly ISystemProxyControl _proxyControl;
    private readonly ILocalizer _loc;
    private readonly MiniMonitorViewModel _miniMonitor;
    private bool _exiting;
    private bool _disposed;

    public VelocixTrayIcon(Window window, ISystemProxyControl proxyControl, ILocalizer loc, MiniMonitorViewModel miniMonitor)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _proxyControl = proxyControl ?? throw new ArgumentNullException(nameof(proxyControl));
        _loc = loc ?? throw new ArgumentNullException(nameof(loc));
        _miniMonitor = miniMonitor ?? throw new ArgumentNullException(nameof(miniMonitor));

        _icon = new WinForms.NotifyIcon
        {
            Icon = TryLoadAppIcon(),
            Visible = true,
            Text = _loc.Get("App.Title"),
        };
        _icon.DoubleClick += (_, _) => ShowWindow();
        _icon.ContextMenuStrip = BuildMenu();

        _window.Closing += OnWindowClosing;
        _window.StateChanged += OnWindowStateChanged;
    }

    /// <summary>Requests a real shutdown (used by the tray "Exit" item), bypassing hide-to-tray.</summary>
    public void RequestExit()
    {
        _exiting = true;
        _window.Close();
    }

    private WinForms.ContextMenuStrip BuildMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        var open = menu.Items.Add(null, image: null, (_, _) => ShowWindow());
        var stop = menu.Items.Add(null, image: null, (_, _) => StopAcceleration());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        // The way back from a click-through mini monitor, which the mouse cannot reach.
        var show = new WinForms.ToolStripMenuItem(null, null, (_, _) => _miniMonitor.IsVisible = !_miniMonitor.IsVisible);
        var clickThrough = new WinForms.ToolStripMenuItem(null, null, (_, _) => _miniMonitor.ClickThrough = !_miniMonitor.ClickThrough);
        var restore = new WinForms.ToolStripMenuItem(null, null, (_, _) => _miniMonitor.RestoreCommand.Execute(null));
        menu.Items.AddRange(new WinForms.ToolStripItem[] { show, clickThrough, restore, new WinForms.ToolStripSeparator() });
        var exit = menu.Items.Add(null, image: null, (_, _) => RequestExit());

        void UpdateMenuItems()
        {
            open.Text = _loc.Get("Tray.Open");
            stop.Text = _loc.Get("Tray.StopAcceleration");
            show.Text = _loc.Get("Mini.Show");
            show.Checked = _miniMonitor.IsVisible;
            clickThrough.Text = _loc.Get("Mini.ClickThrough");
            clickThrough.Checked = _miniMonitor.ClickThrough;
            restore.Text = _loc.Get("Mini.Restore");
            exit.Text = _loc.Get("Tray.Exit");
        }
        UpdateMenuItems();
        menu.Opening += (_, _) => UpdateMenuItems();
        return menu;
    }

    /// <summary>Brings the main window back from the tray.</summary>
    public void ShowWindow()
    {
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void StopAcceleration()
    {
        // Best effort; the control never throws (outcome is returned, not raised).
        try { _proxyControl.Disable(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MultiLAN] tray stop-acceleration failed: {ex.Message}"); }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;        // real exit requested — let it close
        e.Cancel = true;            // otherwise hide to tray and keep running (residency)
        _window.Hide();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_window.WindowState == WindowState.Minimized)
            _window.Hide();          // minimizing also tucks into the tray
    }

    private static Icon TryLoadAppIcon()
    {
        // No bundled .ico yet; fall back to the OS application icon so the tray entry is valid.
        try { return SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Closing -= OnWindowClosing;
        _window.StateChanged -= OnWindowStateChanged;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
