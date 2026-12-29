using System.Text.Json;
using System.Text.Json.Serialization;
using MultiLAN.Presentation.Localization;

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
    [JsonConverter(typeof(LanguageConverter))]
    public AppLanguage Language { get; init; } = AppLanguage.Japanese;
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
        Language = Language == AppLanguage.English ? AppLanguage.English : AppLanguage.Japanese,
        UpdateIntervalSeconds = IsValidUpdateInterval(UpdateIntervalSeconds) ? UpdateIntervalSeconds : DefaultUpdateIntervalSeconds,
        MiniMonitor = (MiniMonitor ?? new MiniMonitorSettings()).Sanitize(),
    };
}

// Unknown language values should never invalidate unrelated settings.
internal sealed class LanguageConverter : JsonConverter<AppLanguage>
{
    public override AppLanguage Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("en"))
            return AppLanguage.English;

        reader.Skip();
        return AppLanguage.Japanese;
    }

    public override void Write(Utf8JsonWriter writer, AppLanguage value, JsonSerializerOptions options)
        => writer.WriteStringValue(value == AppLanguage.English ? "en" : "ja");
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

        return saved is { } p
            ? Resize(new ScreenRect(p.X, p.Y, width, height), width, height, workAreas)
            : DefaultPosition(width, height, workAreas[0]);
    }

    /// <summary>
    /// Where a window goes when it gets another size: fully into the monitor that <paramref name="current"/>
    /// overlaps most. Choosing by the old size matters after a DPI change: a window that grew across
    /// the border could otherwise fall back to the monitor it came from, and change size again.
    /// </summary>
    public static ScreenPoint Resize(ScreenRect current, int width, int height, IReadOnlyList<ScreenRect> workAreas)
    {
        ArgumentNullException.ThrowIfNull(workAreas);
        if (workAreas.Count == 0) return new ScreenPoint(current.X, current.Y);

        long OverlapWith(ScreenRect a)
            => Overlap(current.X, current.Width, a.X, a.Width) * Overlap(current.Y, current.Height, a.Y, a.Height);
        ScreenRect best = workAreas.MaxBy(OverlapWith);
        return OverlapWith(best) > 0
            ? new ScreenPoint(Fit(current.X, width, best.X, best.Width), Fit(current.Y, height, best.Y, best.Height))
            : DefaultPosition(width, height, workAreas[0]);
    }

    /// <summary>Physical pixels that show <paramref name="logicalLength"/> (1/96 inch units) in full at <paramref name="dpi"/>.</summary>
    public static int ToPixels(double logicalLength, uint dpi)
        => (int)Math.Ceiling(Math.Round(logicalLength * dpi / 96, 3)); // rounded first: no extra pixel for floating-point noise

    private static ScreenPoint DefaultPosition(int width, int height, ScreenRect primary) => new(
        Fit(primary.X + primary.Width - width - Margin, width, primary.X, primary.Width),
        Fit(primary.Y + Margin, height, primary.Y, primary.Height));

    private static long Overlap(long start, long length, long areaStart, long areaLength)
        => Math.Max(0, Math.Min(start + length, areaStart + areaLength) - Math.Max(start, areaStart));

    // A window larger than the area keeps its top-left corner visible.
    private static int Fit(int start, int length, int areaStart, int areaLength)
        => Math.Max(areaStart, Math.Min(start, areaStart + areaLength - length));
}
