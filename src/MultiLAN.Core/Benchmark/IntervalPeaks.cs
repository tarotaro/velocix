namespace MultiLAN.Core.Benchmark;

/// <summary>One sampler per direction. All NIC snapshots share the same monotonic timestamp.</summary>
internal sealed class IntervalPeaks
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private readonly Dictionary<string, long> _previous = new();
    private readonly Dictionary<string, double> _peaks = new();
    private TimeSpan _last;

    public double? Total { get; private set; }
    public double? ForNic(string name) => _peaks.TryGetValue(name, out double peak) ? peak : null;

    public void Observe(TimeSpan elapsed, IEnumerable<(string Name, long? Bytes)> snapshot)
    {
        TimeSpan width = elapsed - _last;
        if (width < Interval) return;
        _last = elapsed;
        double scale = 8.0 / 1_000_000 / width.TotalSeconds;
        long? totalDelta = null;
        foreach (var (name, bytes) in snapshot)
        {
            // A null counter means this NIC has never established a connection.
            if (!bytes.HasValue) continue;
            long delta = bytes.Value - _previous.GetValueOrDefault(name);
            _previous[name] = bytes.Value;
            _peaks[name] = Math.Max(_peaks.GetValueOrDefault(name), delta * scale);
            totalDelta = totalDelta.GetValueOrDefault() + delta;
        }
        if (totalDelta.HasValue)
            Total = Math.Max(Total.GetValueOrDefault(), totalDelta.Value * scale);
    }
}
