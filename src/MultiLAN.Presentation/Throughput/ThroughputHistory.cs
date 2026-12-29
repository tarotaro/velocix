namespace MultiLAN.Presentation.Throughput;

/// <summary>
/// In-memory history of measured rates, bounded in both time and size. Every sample is kept for
/// <see cref="RawRetention"/>; the longer ranges are kept as averages over fixed-length buckets,
/// so a 24-hour chart costs about as much to store and draw as a 10-minute one:
/// at most <see cref="MaxRawSamples"/> + 3 × (<see cref="BucketsPerRange"/> + 2) samples in total.
///
/// Averaging never hides missing data: a bucket containing unmeasured time is marked partial
/// (<see cref="ThroughputSample.PartialNics"/>), and one with no measurement stays unmeasured.
/// </summary>
public sealed class ThroughputHistory
{
    /// <summary>How long individual samples are kept; also the longest range drawn from them.</summary>
    public static readonly TimeSpan RawRetention = TimeSpan.FromMinutes(10);

    /// <summary>The longest range, and therefore the retention limit.</summary>
    public static readonly TimeSpan MaxRetention = TimeSpan.FromHours(24);

    /// <summary>Points per line of an averaged range (24 hours = one point per 2 minutes).</summary>
    public const int BucketsPerRange = 720;

    /// <summary>Upper bound of the individual samples (the sampler accepts at most 4 per second).</summary>
    public static readonly int MaxRawSamples = (int)(RawRetention / ThroughputSampler.MinInterval) + 1;

    private readonly List<ThroughputSample> _raw = new();
    private readonly Tier[] _tiers =
    {
        new(TimeSpan.FromHours(1)),
        new(TimeSpan.FromHours(6)),
        new(MaxRetention),
    };

    /// <summary>The individual samples, oldest first.</summary>
    public IReadOnlyList<ThroughputSample> Raw => _raw;

    /// <summary>Total number of samples currently held, over all resolutions.</summary>
    public int Count => _raw.Count + _tiers.Sum(t => t.Count);

    /// <summary>
    /// Names of every NIC still measured somewhere in the history. The longest tier alone decides:
    /// it covers everything the individual samples and the shorter tiers hold.
    /// </summary>
    public IReadOnlySet<string> NicNames() => _tiers[^1].NicNames();

    /// <summary>Time covered by one point of <paramref name="range"/>; null = individual samples.</summary>
    public static TimeSpan? BucketLength(TimeSpan range)
        => range <= RawRetention ? null : range / BucketsPerRange;

    public void Add(ThroughputSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        _raw.Add(sample);
        TimeSpan oldest = sample.Time - RawRetention;
        _raw.RemoveRange(0, FirstAtOrAfter(_raw, oldest));
        // Holds whatever the timing of the samples was.
        if (_raw.Count > MaxRawSamples) _raw.RemoveRange(0, _raw.Count - MaxRawSamples);
        foreach (Tier tier in _tiers) tier.Add(sample);
    }

    /// <summary>The samples to draw for <paramref name="range"/>, oldest first.</summary>
    public IReadOnlyList<ThroughputSample> For(TimeSpan range)
        => range <= RawRetention ? _raw : _tiers.First(t => t.Range >= range || t.Range == MaxRetention).Snapshot();

    private static int FirstAtOrAfter(List<ThroughputSample> samples, TimeSpan time)
    {
        int index = 0;
        while (index < samples.Count && samples[index].Time < time) index++;
        return index;
    }

    /// <summary>One averaged resolution: finished buckets plus the one being filled.</summary>
    private sealed class Tier(TimeSpan range)
    {
        private readonly TimeSpan _bucketLength = BucketLength(range)!.Value;
        private readonly List<ThroughputSample> _finished = new();
        private Bucket? _open;

        public TimeSpan Range => range;
        public int Count => _finished.Count + (_open is null ? 0 : 1);

        public void Add(ThroughputSample sample)
        {
            long index = (long)Math.Floor(sample.Time / _bucketLength);
            if (_open is not null && _open.Index != index)
            {
                _finished.Add(_open.ToSample());
                _open = null;
            }
            (_open ??= new Bucket(index)).Add(sample);
            _finished.RemoveRange(0, FirstAtOrAfter(_finished, sample.Time - range));
        }

        public HashSet<string> NicNames()
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ThroughputSample bucket in _finished) names.UnionWith(bucket.PerNic.Keys);
            if (_open is not null) names.UnionWith(_open.NicNames);
            return names;
        }

        public IReadOnlyList<ThroughputSample> Snapshot()
            => _open is null ? _finished.ToArray() : _finished.Append(_open.ToSample()).ToArray();
    }

    private sealed class Bucket(long index)
    {
        private readonly Dictionary<string, Mean> _nics = new(StringComparer.Ordinal);
        private readonly Mean _total = new();
        private int _samples;
        private TimeSpan _time, _duration;

        public long Index => index;
        public IEnumerable<string> NicNames => _nics.Keys;

        public void Add(ThroughputSample sample)
        {
            _samples++;
            _time = sample.Time;
            _duration += sample.Duration;
            if (sample.Total is { } total) _total.Add(total, sample.Duration);
            foreach ((string name, ThroughputRate rate) in sample.PerNic)
            {
                if (!_nics.TryGetValue(name, out Mean? mean)) _nics[name] = mean = new Mean();
                mean.Add(rate, sample.Duration);
            }
        }

        public ThroughputSample ToSample() => new(
            _time,
            _total.Count > 0 ? _total.Rate : null,
            _nics.ToDictionary(n => n.Key, n => n.Value.Rate, StringComparer.Ordinal))
        {
            Duration = _duration,
            IsTotalPartial = _total.Count > 0 && _total.Count < _samples,
            PartialNics = _nics.Where(n => n.Value.Count < _samples).Select(n => n.Key).ToHashSet(StringComparer.Ordinal),
        };
    }

    /// <summary>Time-weighted, i.e. bytes transferred ÷ time measured.</summary>
    private sealed class Mean
    {
        private double _received, _sent, _seconds;

        public int Count { get; private set; }

        public ThroughputRate Rate => _seconds > 0 ? new(_received / _seconds, _sent / _seconds) : default;

        public void Add(ThroughputRate rate, TimeSpan duration)
        {
            Count++;
            _seconds += duration.TotalSeconds;
            _received += rate.ReceivedBitsPerSecond * duration.TotalSeconds;
            _sent += rate.SentBitsPerSecond * duration.TotalSeconds;
        }
    }
}
