namespace MultiLAN.Presentation.Windowing;

/// <summary>A size in WPF units (1/96 inch), independent of the DPI.</summary>
public readonly record struct LogicalSize(double Width, double Height);

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// Keeps the logical size of the main window when the DPI of its monitor changes, and keeps the
/// window at or above its minimum size (VELO-114). WPF scales the content on such a move, but the
/// window can keep its old pixels (seen on Windows in VELO-112): 1080x720 pixels are only 540x360
/// units at 200%, below the minimum of 820x520.
///
/// This class only decides; the view reports window messages and applies the result. If WPF or
/// Windows has already given the window the right size, the answer is "leave it alone".
/// </summary>
public sealed class MainWindowSizer
{
    public const int WmSize = 0x0005;
    public const int WmSizing = 0x0214;
    public const int WmEnterSizeMove = 0x0231;
    public const int WmExitSizeMove = 0x0232;

    private const double UnitsPerInch = 96;

    private readonly LogicalSize _minimum;
    private LogicalSize _preferred;
    private (int Width, int Height) _settledPixels;
    private uint _settledDpi; // 0 = never settled
    private bool _inSizeMove;
    private bool _userSized;

    /// <param name="initial">The size declared for the window.</param>
    /// <param name="minimum">The minimum size declared for the window.</param>
    public MainWindowSizer(LogicalSize initial, LogicalSize minimum)
    {
        _minimum = minimum;
        _preferred = new LogicalSize(Math.Max(initial.Width, minimum.Width), Math.Max(initial.Height, minimum.Height));
    }

    /// <summary>Follows the window messages that concern the size.</summary>
    /// <returns>True when <see cref="Settle"/> should run once the message has been processed.</returns>
    public bool OnMessage(int message)
    {
        switch (message)
        {
            case WmEnterSizeMove:
                _inSizeMove = true;
                _userSized = false;
                return false;
            case WmSizing: // sent while a border is dragged, not while the window is moved
                _userSized = true;
                return false;
            case WmExitSizeMove:
                _inSizeMove = false;
                return true;
            case WmSize:
                return !_inSizeMove;
            default:
                return false;
        }
    }

    /// <summary>
    /// Compares the window with the size it should have.
    /// </summary>
    /// <param name="window">Current window rectangle.</param>
    /// <param name="dpi">Current DPI of the window; 0 = unknown.</param>
    /// <param name="workArea">Work area of the monitor that holds most of the window.</param>
    /// <param name="monitorDpi">DPI of that monitor; 0 = unknown. See <see cref="MoveOntoMonitor"/>.</param>
    /// <param name="isFreelySized">
    /// False while the window is maximized, minimized or snapped. Windows owns the size then; a DPI
    /// change stays pending until the window is back to normal.
    /// </param>
    /// <returns>The rectangle to apply, or null when the window must be left alone.</returns>
    public PixelRect? Settle(PixelRect window, uint dpi, PixelRect workArea, uint monitorDpi, bool isFreelySized)
    {
        // Not while dragging: a size change at the border between two monitors can move most of the
        // window back over it, and the DPI would flip to and fro.
        if (_inSizeMove || !isFreelySized || dpi == 0) return null;

        double scale = dpi / UnitsPerInch;
        int minWidth = MinimumPixels(_minimum.Width, scale);
        int minHeight = MinimumPixels(_minimum.Height, scale);
        int width = Math.Max(window.Width, minWidth);
        int height = Math.Max(window.Height, minHeight);

        if (dpi == _settledDpi || _userSized)
        {
            // The current size was chosen by the user (or by another program): remember it. An axis
            // that still has the size applied last is skipped, so rounding never adds up and a size
            // that was limited to a small monitor does not replace the preferred one.
            bool newDpi = dpi != _settledDpi;
            _preferred = new LogicalSize(
                newDpi || !Same(width, _settledPixels.Width) ? width / scale : _preferred.Width,
                newDpi || !Same(height, _settledPixels.Height) ? height / scale : _preferred.Height);
        }
        else
        {
            (width, height) = PreferredPixels(scale, workArea);
        }

        if (monitorDpi != 0 && monitorDpi != dpi)
            return MoveOntoMonitor(window, dpi, workArea, monitorDpi);

        // One pixel of difference is rounding by WPF, unless it is the one below the minimum.
        if (Same(window.Width, width) && window.Width >= minWidth) width = window.Width;
        if (Same(window.Height, height) && window.Height >= minHeight) height = window.Height;

        _userSized = false;
        _settledDpi = dpi;
        _settledPixels = (width, height);
        if (width == window.Width && height == window.Height) return null;

        // Fully into the monitor whose DPI was used, so that the new size cannot change the DPI again.
        return new PixelRect(
            Fit(window.X, width, workArea.X, workArea.Width),
            Fit(window.Y, height, workArea.Y, workArea.Height),
            width,
            height);
    }

    /// <summary>
    /// Handles a window dropped across the border of two monitors. Windows holds the DPI change back
    /// when the rescaled window would be mostly on the old monitor again, so the window stays there
    /// with the DPI of one monitor and most of its area on the other (seen in VELO-115).
    ///
    /// This only moves the window (and shrinks it if the monitor is too small). Once it is inside the
    /// monitor, Windows changes the DPI, and the next <see cref="Settle"/> gives it its size.
    /// </summary>
    private PixelRect? MoveOntoMonitor(PixelRect window, uint dpi, PixelRect workArea, uint monitorDpi)
    {
        double scale = dpi / UnitsPerInch;
        int width = Math.Max(MinimumPixels(_minimum.Width, scale), Math.Min(window.Width, workArea.Width));
        int height = Math.Max(MinimumPixels(_minimum.Height, scale), Math.Min(window.Height, workArea.Height));

        // Room for the size before and after the DPI change, or Windows would hold it back again.
        (int nextWidth, int nextHeight) = PreferredPixels(monitorDpi / UnitsPerInch, workArea);
        var target = new PixelRect(
            Fit(window.X, Math.Max(width, nextWidth), workArea.X, workArea.Width),
            Fit(window.Y, Math.Max(height, nextHeight), workArea.Y, workArea.Height),
            width,
            height);

        // The DPI of the window, not of the monitor: the change is still to come, and the size that
        // Windows gives the window with it must not be taken for the user's choice.
        _userSized = false;
        _settledDpi = dpi;
        _settledPixels = (width, height);
        return target == window ? null : target;
    }

    // Limited to the monitor, but the minimum wins on a monitor smaller than that.
    private (int Width, int Height) PreferredPixels(double scale, PixelRect workArea) => (
        Math.Max(MinimumPixels(_minimum.Width, scale), Math.Min((int)Math.Round(_preferred.Width * scale), workArea.Width)),
        Math.Max(MinimumPixels(_minimum.Height, scale), Math.Min((int)Math.Round(_preferred.Height * scale), workArea.Height)));

    private static bool Same(int a, int b) => Math.Abs(a - b) <= 1;

    // Rounded up, so that the result is never below the minimum; rounded to 3 digits first, so that
    // floating-point noise does not add a pixel.
    private static int MinimumPixels(double length, double scale) => (int)Math.Ceiling(Math.Round(length * scale, 3));

    // A window larger than the area keeps its top-left corner, and so its title bar, visible.
    private static int Fit(int start, int length, int areaStart, int areaLength)
        => Math.Max(areaStart, Math.Min(start, areaStart + areaLength - length));
}
