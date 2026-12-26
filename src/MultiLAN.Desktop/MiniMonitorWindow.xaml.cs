using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using MultiLAN.Presentation.Settings;
using MultiLAN.Presentation.ViewModels;
using WinForms = System.Windows.Forms;

namespace MultiLAN.Desktop;

/// <summary>
/// The mini monitor. State and placement rules live in <see cref="MiniMonitorViewModel"/> and
/// <see cref="WindowPlacement"/>; this only applies them. Positions are physical pixels, read and
/// set through Win32, because WPF units have no single meaning across monitors of different DPI.
/// Rendering and mouse behaviour have not been verified on a Windows machine yet.
/// </summary>
public partial class MiniMonitorWindow : Window
{
    private readonly MiniMonitorViewModel _state;
    private readonly Action _openMainWindow;
    private readonly double _logicalWidth;
    private bool _dragging;

    public MiniMonitorWindow(DashboardViewModel dashboard, Action openMainWindow)
    {
        _state = dashboard.MiniMonitor;
        _openMainWindow = openMainWindow;
        DataContext = dashboard;
        InitializeComponent();
        _logicalWidth = Width; // WPF overwrites Width with whatever size the window gets
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(OnWindowMessage);
        ApplyWindowStyles();
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_state.AnswerHitTest(message) is not { } answer) return 0;
        handled = true;
        return answer;
    }

    /// <summary>
    /// Applies click-through, and keeps the window out of Alt+Tab. Click-through needs these styles
    /// as well as the hit-test answer: HTTRANSPARENT only hands the mouse to windows of this
    /// thread, while a layered window with WS_EX_TRANSPARENT also lets other applications have it.
    /// </summary>
    public void ApplyWindowStyles()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        nint style = Native.GetWindowLongPtr(handle, Native.ExtendedStyle) | Native.ToolWindow | Native.Layered;
        style = _state.ClickThrough ? style | Native.Transparent : style & ~Native.Transparent;
        Native.SetWindowLongPtr(handle, Native.ExtendedStyle, style);
    }

    /// <summary>Moves the window to its saved (or default) position once its size is known.</summary>
    public void Place()
    {
        ScreenPoint? target = _state.Position;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            MoveTo(target);
            // The monitor may have another DPI, and so need another size. Start again from the
            // target: the position just used was worked out for the old size.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                FitToDpi();
                MoveTo(target);
            });
        });
    }

    private void MoveTo(ScreenPoint? target)
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || !Native.GetWindowRect(handle, out Native.Rect rect)) return;
        ScreenPoint point = WindowPlacement.Restore(target, rect.Right - rect.Left, rect.Bottom - rect.Top, WorkAreas());
        Native.SetWindowPos(handle, 0, point.X, point.Y, 0, 0, Native.NoSize | Native.NoZOrder | Native.NoActivate);
    }

    private static ScreenRect[] WorkAreas() => WinForms.Screen.AllScreens
        .OrderByDescending(s => s.Primary)
        .Select(s => new ScreenRect(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height))
        .ToArray();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // Not while dragging: a size change at the border between two monitors can move most of the
        // window back over it, and the DPI would flip to and fro.
        if (!_dragging) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FitToDpi);
    }

    /// <summary>
    /// Gives the window the pixel size its content needs at the DPI of its monitor. WPF does not do
    /// this reliably (VELO-112): the content is scaled, but the window can keep its old pixels.
    /// Does nothing when the size is right already.
    /// </summary>
    private void FitToDpi()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || Content is not UIElement content || !Native.GetWindowRect(handle, out Native.Rect rect)) return;
        uint dpi = Native.GetDpiForWindow(handle);
        if (dpi == 0) return;

        content.InvalidateMeasure();
        content.Measure(new Size(_logicalWidth, double.PositiveInfinity));
        int width = WindowPlacement.ToPixels(_logicalWidth, dpi);
        int height = WindowPlacement.ToPixels(content.DesiredSize.Height, dpi);
        var current = new ScreenRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        if (Math.Abs(current.Width - width) <= 1 && Math.Abs(current.Height - height) <= 1) return; // WPF may round differently

        ScreenPoint point = WindowPlacement.Resize(current, width, height, WorkAreas());
        // While it sizes to its content, WPF replaces the size given here with that of the old layout.
        SizeToContent = SizeToContent.Manual;
        Native.SetWindowPos(handle, 0, point.X, point.Y, width, height, Native.NoZOrder | Native.NoActivate);
        SizeToContent = SizeToContent.Height;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
        {
            _openMainWindow();
            return;
        }
        if (e.ButtonState != MouseButtonState.Pressed) return;
        _dragging = true;
        try { DragMove(); } // returns when the button is released
        finally { _dragging = false; }
        FitToDpi();
        if (Native.GetWindowRect(new WindowInteropHelper(this).Handle, out Native.Rect rect))
            _state.Position = new ScreenPoint(rect.Left, rect.Top);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Alt+F4 hides it, like the switch on the dashboard. Handled here rather than in Closing,
        // which also runs at sign-out and would then store "hidden".
        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            _state.IsVisible = false;
        }
        base.OnPreviewKeyDown(e);
    }

    private static class Native
    {
        public const int ExtendedStyle = -20; // GWL_EXSTYLE
        public const nint Transparent = 0x20; // WS_EX_TRANSPARENT
        public const nint ToolWindow = 0x80; // WS_EX_TOOLWINDOW
        public const nint Layered = 0x80000; // WS_EX_LAYERED
        public const uint NoSize = 0x1, NoZOrder = 0x4, NoActivate = 0x10;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern nint GetWindowLongPtr(nint window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern nint SetWindowLongPtr(nint window, int index, nint value);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint window, out Rect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    }
}

/// <summary>Shows, hides and updates the mini monitor window as its state changes.</summary>
public sealed class MiniMonitorController : IDisposable
{
    private readonly DashboardViewModel _dashboard;
    private readonly Action _openMainWindow;
    private MiniMonitorWindow? _window;

    public MiniMonitorController(DashboardViewModel dashboard, Action openMainWindow)
    {
        _dashboard = dashboard;
        _openMainWindow = openMainWindow;
        _dashboard.MiniMonitor.PropertyChanged += OnStateChanged;
        _dashboard.MiniMonitor.PlacementReset += OnPlacementReset;
        Apply();
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e) => Apply();

    private void OnPlacementReset(object? sender, EventArgs e) => _window?.Place();

    private void Apply()
    {
        if (!_dashboard.MiniMonitor.IsVisible)
        {
            _window?.Hide();
            return;
        }

        if (_window is null)
        {
            _window = new MiniMonitorWindow(_dashboard, _openMainWindow);
            _window.Closed += (_, _) => _window = null;
        }
        if (!_window.IsVisible)
        {
            _window.Show();
            _window.Place(); // monitors may have changed while it was hidden
        }
        _window.ApplyWindowStyles();
    }

    public void Dispose()
    {
        _dashboard.MiniMonitor.PropertyChanged -= OnStateChanged;
        _dashboard.MiniMonitor.PlacementReset -= OnPlacementReset;
    }
}
