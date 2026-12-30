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

/// <summary>One line's measured value and whether it covers only part of the bucket.</summary>
public sealed record ChartInspectionValue(string Name, double? BitsPerSecond, bool IsPartial);

/// <summary>The existing sample or bucket selected at a plot position.</summary>
public sealed record ChartInspection(
    double X, DateTimeOffset? TimestampUtc, IReadOnlyList<ChartInspectionValue> Values);

/// <summary>Resolution-independent chart geometry and lookup of the samples used to draw it.</summary>
public sealed record ThroughputChart(double MaxBitsPerSecond, IReadOnlyList<ChartSeries> Series)
{
    /// <summary>Smallest axis maximum, so an idle link does not magnify noise to full height.</summary>
    public const double MinAxisBitsPerSecond = 1_000_000;

    public static readonly ThroughputChart Empty = new(MinAxisBitsPerSecond, Array.Empty<ChartSeries>());

    public bool HasData => Series.Any(s => s.Segments.Count > 0);

    public TimeSpan? BucketLength { get; private init; }

    private TimeSpan Start { get; init; }
    private TimeSpan Range { get; init; }
    private IReadOnlyList<ThroughputSample> Samples { get; init; } = Array.Empty<ThroughputSample>();
    private Func<ThroughputSample, IReadOnlyList<ChartInspectionValue>>? InspectSample { get; init; }

    /// <summary>
    /// Selects the interval containing X, with each endpoint belonging to the interval ending
    /// there. Returns null for gaps with no sample or positions outside the plot.
    /// </summary>
    public ChartInspection? Inspect(double x)
    {
        if (!double.IsFinite(x) || x < 0 || x > 1 || InspectSample is null) return null;

        // Find the first visible sample at or to the right of the pointer.
        int lo = 0, hi = Samples.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (PlotX(Samples[mid].Time) < x) lo = mid + 1;
            else hi = mid;
        }
        if (lo == Samples.Count) return null;

        ThroughputSample sample = Samples[lo];
        double end = PlotX(sample.Time);
        // A tier can omit whole buckets. Its Duration is the sum of measured time, so
        // use the bucket boundary for lookup and report partial coverage per line.
        TimeSpan from = BucketLength is { } length
            ? length * (Math.Ceiling(sample.Time / length) - 1)
            : sample.Time - sample.Duration;
        if (x != end && x <= PlotX(from)) return null;

        return new ChartInspection(end, sample.TimestampUtc, InspectSample(sample));
    }

    private double PlotX(TimeSpan time) => (time - Start) / Range;

    /// <param name="samples">Samples in time order; the last one marks "now".</param>
    /// <param name="range">Visible time span.</param>
    /// <param name="series">Per line: color slot and value selector (null = not measured).</param>
    /// <param name="isPartial">
    /// True when the line's value covers only part of the sample's interval. The value is then
    /// drawn as a separate point, so the unmeasured part still shows as a break.
    /// </param>
    /// <param name="nameForSlot">Display names for inspection, including the total line.</param>
    /// <param name="bucketLength">The grid interval for an averaged range.</param>
    public static ThroughputChart Build(
        IReadOnlyList<ThroughputSample> samples,
        TimeSpan range,
        IReadOnlyList<(int Slot, Func<ThroughputSample, double?> Value)> series,
        Func<ThroughputSample, int, bool>? isPartial = null,
        Func<int, string>? nameForSlot = null,
        TimeSpan? bucketLength = null)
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
        // Put the total first in inspection. Draw order keeps it on top of the NIC lines.
        var inspectionLines = series.OrderBy(line => line.Slot).ToArray();
        return new ThroughputChart(max, lines)
        {
            Start = start,
            Range = range,
            Samples = visible,
            BucketLength = bucketLength,
            InspectSample = nameForSlot is null ? null : sample => inspectionLines.Select(line =>
                new ChartInspectionValue(nameForSlot(line.Slot), line.Value(sample),
                    isPartial?.Invoke(sample, line.Slot) ?? false)).ToArray(),
        };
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
