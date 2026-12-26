using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Theming;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Windowing;

namespace MultiLAN.Desktop;

/// <summary>
/// The main window. The size rules for monitors of different DPI live in
/// <see cref="MainWindowSizer"/>; this only reports to it and applies its answer. What has been checked
/// on a Windows machine, and what has not, is in docs/ACCEPTANCE_RUNBOOK.md §12.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowSizer _sizer;
    private bool _settleQueued;

    public MainWindow()
    {
        InitializeComponent();
        _sizer = new MainWindowSizer(new LogicalSize(Width, Height), new LogicalSize(MinWidth, MinHeight));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(OnWindowMessage);
        QueueSettle();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        QueueSettle();
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_sizer.OnMessage(message)) QueueSettle();
        return 0;
    }

    // Queued, so that WPF has finished its own handling of the message and of the new DPI.
    private void QueueSettle()
    {
        if (_settleQueued) return;
        _settleQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _settleQueued = false;
            SettleSize();
        });
    }

    private void SettleSize()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || !Native.GetWindowRect(handle, out Native.Rect rect)) return;
        var monitor = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        nint monitorHandle = Native.MonitorFromWindow(handle, Native.DefaultToNearest);
        if (!Native.GetMonitorInfo(monitorHandle, ref monitor)) return;
        if (Native.GetDpiForMonitor(monitorHandle, Native.EffectiveDpi, out uint monitorDpi, out _) != 0) monitorDpi = 0;

        bool isFreelySized = !Native.IsIconic(handle) && !Native.IsZoomed(handle) && !Native.IsWindowArranged(handle);
        if (_sizer.Settle(ToPixelRect(rect), Native.GetDpiForWindow(handle), ToPixelRect(monitor.WorkArea), monitorDpi, isFreelySized) is { } target)
        {
            Native.SetWindowPos(handle, 0, target.X, target.Y, target.Width, target.Height,
                Native.NoZOrder | Native.NoActivate);
        }
    }

    private static PixelRect ToPixelRect(Native.Rect r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    // Theme and language are view-level concerns; toggling them here keeps the view model free
    // of WPF/UI policy.
    private void OnToggleTheme(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        LocalizationManager loc = LocalizationProvider.Current;
        loc.Language = loc.Language == AppLanguage.Japanese ? AppLanguage.English : AppLanguage.Japanese;
    }

    private static class Native
    {
        public const uint NoZOrder = 0x4, NoActivate = 0x10;
        public const uint DefaultToNearest = 2; // MONITOR_DEFAULTTONEAREST
        public const int EffectiveDpi = 0; // MDT_EFFECTIVE_DPI

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MonitorInfo
        {
            public int Size;
            public Rect Monitor;
            public Rect WorkArea;
            public uint Flags;
        }

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint window, out Rect rect);

        [DllImport("user32.dll")]
        public static extern nint MonitorFromWindow(nint window, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsZoomed(nint window);

        // True for a window placed by Snap. Exported by user32 since Windows 10 1903.
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowArranged(nint window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    }
}
