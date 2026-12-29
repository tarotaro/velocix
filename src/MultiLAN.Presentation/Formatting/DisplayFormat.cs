using System.Globalization;

namespace MultiLAN.Presentation.Formatting;

/// <summary>
/// Culture-invariant display formatting for byte counts and link/line rates. Pure functions,
/// unit-testable, shared by the view models and (via converters) the WPF views.
/// </summary>
public static class DisplayFormat
{
    private static readonly string[] ByteUnits = { "B", "KB", "MB", "GB", "TB", "PB" };
    private static readonly string[] BitRateUnits = { "bps", "Kbps", "Mbps", "Gbps", "Tbps" };

    /// <summary>Formats a byte count with binary (1024) scaling, e.g. 1_572_864 → "1.50 MB".</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "—";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0} {1}", bytes, ByteUnits[unit])
            : string.Format(CultureInfo.InvariantCulture, "{0:0.00} {1}", value, ByteUnits[unit]);
    }

    /// <summary>
    /// Formats a measured rate in bits/second with decimal (1000) scaling and fixed decimals,
    /// so live values do not change width every second, e.g. 943_200_000 → "943.20 Mbps".
    /// </summary>
    public static string BitRate(double bitsPerSecond)
    {
        double value = bitsPerSecond;
        int unit = 0;
        while (value >= 1000 && unit < BitRateUnits.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        return string.Format(CultureInfo.InvariantCulture, unit == 0 ? "{0:0} {1}" : "{0:0.00} {1}", value, BitRateUnits[unit]);
    }

    /// <summary>Formats a percentage with one fixed decimal, e.g. "3.0 %".</summary>
    public static string Percent(double percent) => string.Format(CultureInfo.InvariantCulture, "{0:0.0} %", percent);

    /// <summary>
    /// Formats an average TCP RTT with its connection count, e.g. "1.25 ms (n=4)"; null when
    /// it was not measured, so callers substitute a localized label instead of a number.
    /// A negative average is not a possible measurement, so it counts as not measured too
    /// instead of rendering a negative number (VELO-183). Zero stays a measured value.
    /// </summary>
    public static string? TcpRttOrNull(TimeSpan? average, int samples)
        => average is { } rtt && rtt >= TimeSpan.Zero && samples > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.00} ms (n={1})", rtt.TotalMilliseconds, samples)
            : null;

    /// <summary>
    /// Formats a link speed in bits/second with decimal (1000) scaling, e.g.
    /// 2_500_000_000 → "2.5 Gbps". A negative value (unknown) returns null so callers can
    /// substitute a localized "unknown" label.
    /// </summary>
    public static string? LinkSpeedBitsPerSecondOrNull(long bitsPerSecond)
    {
        if (bitsPerSecond < 0) return null;
        if (bitsPerSecond == 0) return "0 bps";
        double value = bitsPerSecond;
        int unit = 0;
        while (value >= 1000 && unit < BitRateUnits.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        // Trim a trailing ".0" so 2.5 Gbps and 1 Gbps both read naturally.
        string number = value % 1 == 0
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);
        return string.Format(CultureInfo.InvariantCulture, "{0} {1}", number, BitRateUnits[unit]);
    }
}
