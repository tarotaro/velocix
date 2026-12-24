namespace MultiLAN.Presentation.Settings;

/// <summary>
/// The GUI's per-user display settings. Anything that concerns routing belongs to the service
/// (docs/ARCHITECTURE.md §5) and is not stored here. Holds no credentials and changes no Windows setting.
/// Immutable; every instance obtained from <see cref="Sanitize"/> is within its valid ranges.
/// </summary>
public sealed record GuiSettings
{
    public const int CurrentSchema = 1;

    public const double DefaultUpdateIntervalSeconds = 1;
    public const double MinUpdateIntervalSeconds = 0.5;
    public const double MaxUpdateIntervalSeconds = 10;

    public int Schema { get; init; } = CurrentSchema;
    public double UpdateIntervalSeconds { get; init; } = DefaultUpdateIntervalSeconds;
    public MiniMonitorSettings MiniMonitor { get; init; } = new();

    public static bool IsValidUpdateInterval(double seconds)
        => seconds is >= MinUpdateIntervalSeconds and <= MaxUpdateIntervalSeconds; // false for NaN

    /// <summary>
    /// Replaces every unusable value with its default, so one bad entry in a hand-edited file
    /// does not discard the rest.
    /// </summary>
    public GuiSettings Sanitize() => new()
    {
        UpdateIntervalSeconds = IsValidUpdateInterval(UpdateIntervalSeconds) ? UpdateIntervalSeconds : DefaultUpdateIntervalSeconds,
        MiniMonitor = (MiniMonitor ?? new MiniMonitorSettings()).Sanitize(),
    };
}

/// <summary>State of the mini monitor window, restored at the next start.</summary>
public sealed record MiniMonitorSettings
{
    /// <summary>Lower bound: a fully transparent window could not be found again.</summary>
    public const int MinOpacityPercent = 20;

    public bool IsVisible { get; init; }
    public bool AlwaysOnTop { get; init; } = true;
    public int OpacityPercent { get; init; } = 90;

    /// <summary>Mouse input passes through to the window below; turned off from the dashboard or the tray.</summary>
    public bool ClickThrough { get; init; }

    /// <summary>Top-left corner in physical screen pixels; null = default position.</summary>
    public ScreenPoint? Position { get; init; }

    internal MiniMonitorSettings Sanitize()
        => this with { OpacityPercent = Math.Clamp(OpacityPercent, MinOpacityPercent, 100) };
}

public readonly record struct ScreenPoint(int X, int Y);

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height);

/// <summary>Decides where a window goes, so that a saved position can never put it out of reach.</summary>
public static class WindowPlacement
{
    private const int Margin = 16;

    /// <param name="saved">Saved top-left corner, or null.</param>
    /// <param name="workAreas">Work areas of the connected monitors, the primary one first.</param>
    /// <returns>
    /// The saved position moved fully into the monitor it overlaps most, or the top right corner
    /// of the primary monitor when nothing was saved or that monitor is gone.
    /// </returns>
    public static ScreenPoint Restore(ScreenPoint? saved, int width, int height, IReadOnlyList<ScreenRect> workAreas)
    {
        ArgumentNullException.ThrowIfNull(workAreas);
        if (workAreas.Count == 0) return saved ?? default;

        if (saved is { } p)
        {
            ScreenRect best = workAreas.MaxBy(a => Overlap(p.X, width, a.X, a.Width) * Overlap(p.Y, height, a.Y, a.Height));
            if (Overlap(p.X, width, best.X, best.Width) > 0 && Overlap(p.Y, height, best.Y, best.Height) > 0)
                return new ScreenPoint(Fit(p.X, width, best.X, best.Width), Fit(p.Y, height, best.Y, best.Height));
        }

        ScreenRect primary = workAreas[0];
        return new ScreenPoint(
            Fit(primary.X + primary.Width - width - Margin, width, primary.X, primary.Width),
            Fit(primary.Y + Margin, height, primary.Y, primary.Height));
    }

    private static long Overlap(long start, long length, long areaStart, long areaLength)
        => Math.Max(0, Math.Min(start + length, areaStart + areaLength) - Math.Max(start, areaStart));

    // A window larger than the area keeps its top-left corner visible.
    private static int Fit(int start, int length, int areaStart, int areaLength)
        => Math.Max(areaStart, Math.Min(start, areaStart + areaLength - length));
}
