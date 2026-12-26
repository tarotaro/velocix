namespace MultiLAN.Presentation.Throughput;

/// <summary>A point in plot space: X 0 (oldest) to 1 (now), Y 0 (zero rate) to 1 (axis maximum).</summary>
public readonly record struct ChartPoint(double X, double Y);

/// <summary>
/// One line of the chart. Each segment is an unbroken run of measured intervals; the space
/// between two segments is unmeasured and must not be bridged. A segment may hold one point.
/// </summary>
/// <param name="Slot">Stable color slot of the NIC, or <see cref="TotalSlot"/>.</param>
public sealed record ChartSeries(int Slot, IReadOnlyList<IReadOnlyList<ChartPoint>> Segments)
{
    public const int TotalSlot = -1;
}

/// <summary>Resolution-independent chart geometry; the WPF control only scales and strokes it.</summary>
public sealed record ThroughputChart(double MaxBitsPerSecond, IReadOnlyList<ChartSeries> Series)
{
    /// <summary>Smallest axis maximum, so an idle link does not magnify noise to full height.</summary>
    public const double MinAxisBitsPerSecond = 1_000_000;

    public static readonly ThroughputChart Empty = new(MinAxisBitsPerSecond, Array.Empty<ChartSeries>());

    public bool HasData => Series.Any(s => s.Segments.Count > 0);

    /// <param name="samples">Samples in time order; the last one marks "now".</param>
    /// <param name="range">Visible time span.</param>
    /// <param name="series">Per line: color slot and value selector (null = not measured).</param>
    /// <param name="isPartial">
    /// True when the line's value covers only part of the sample's interval. The value is then
    /// drawn as a separate point, so the unmeasured part still shows as a break.
    /// </param>
    public static ThroughputChart Build(
        IReadOnlyList<ThroughputSample> samples,
        TimeSpan range,
        IReadOnlyList<(int Slot, Func<ThroughputSample, double?> Value)> series,
        Func<ThroughputSample, int, bool>? isPartial = null)
    {
        if (samples.Count == 0) return Empty;

        TimeSpan start = samples[^1].Time - range;
        List<ThroughputSample> visible = samples.Where(s => s.Time >= start).ToList();
        double peak = series.SelectMany(line => visible.Select(line.Value)).Max() ?? 0;
        double max = NiceCeiling(peak);

        var lines = new List<ChartSeries>(series.Count);
        foreach ((int slot, Func<ThroughputSample, double?> value) in series)
        {
            var segments = new List<IReadOnlyList<ChartPoint>>();
            List<ChartPoint>? open = null;
            foreach (ThroughputSample sample in visible)
            {
                if (value(sample) is not { } rate)
                {
                    open = null;
                    continue;
                }
                bool partial = isPartial?.Invoke(sample, slot) ?? false;
                if (open is null || partial) segments.Add(open = new List<ChartPoint>());
                open.Add(new ChartPoint((sample.Time - start) / range, rate / max));
                if (partial) open = null;
            }
            lines.Add(new ChartSeries(slot, segments));
        }
        return new ThroughputChart(max, lines);
    }

    /// <summary>Rounds up to 1, 2 or 5 × 10ⁿ so the axis labels stay readable.</summary>
    public static double NiceCeiling(double value)
    {
        if (value <= MinAxisBitsPerSecond) return MinAxisBitsPerSecond;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (int step in new[] { 1, 2, 5 })
            if (value <= step * magnitude) return step * magnitude;
        return 10 * magnitude;
    }
}
