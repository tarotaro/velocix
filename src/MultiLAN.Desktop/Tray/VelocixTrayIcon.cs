using System.ComponentModel;
using System.Drawing;
using System.Windows;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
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
    private bool _exiting;
    private bool _disposed;

    public VelocixTrayIcon(Window window, ISystemProxyControl proxyControl, ILocalizer loc)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _proxyControl = proxyControl ?? throw new ArgumentNullException(nameof(proxyControl));
        _loc = loc ?? throw new ArgumentNullException(nameof(loc));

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
        menu.Items.Add(_loc.Get("Tray.Open"), image: null, (_, _) => ShowWindow());
        menu.Items.Add(_loc.Get("Tray.StopAcceleration"), image: null, (_, _) => StopAcceleration());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_loc.Get("Tray.Exit"), image: null, (_, _) => RequestExit());
        return menu;
    }

    private void ShowWindow()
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
