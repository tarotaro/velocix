using System.ComponentModel;
using System.Globalization;
using MultiLAN.Presentation.Formatting;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Throughput;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>A selectable time span of the throughput chart.</summary>
public sealed class ThroughputRangeOption : ObservableObject
{
    private readonly ILocalizer _loc;
    private readonly string _key;

    internal ThroughputRangeOption(TimeSpan range, string key, ILocalizer localizer)
        => (Range, _key, _loc) = (range, key, localizer);

    public TimeSpan Range { get; }
    public string Label => _loc.Get(_key);

    internal void RaiseLabelChanged() => OnPropertyChanged(nameof(Label));
}

/// <summary>One legend entry: the line's identity plus its latest measured rates.</summary>
public sealed record ThroughputLegendItem(int Slot, string Name, string RateText);

/// <summary>
/// The dashboard's real-time throughput section: latest measured rates and the receive/send
/// charts, over at most 24 hours. The history is in memory only (see <see cref="ThroughputHistory"/>).
/// </summary>
public sealed class ThroughputViewModel : ObservableObject, IDisposable
{
    private readonly ILocalizer _loc;
    private readonly PropertyChangedEventHandler _locHandler;
    private readonly ThroughputSampler _sampler = new();
    private readonly ThroughputHistory _history = new();
    // Keep occupied color slots in display order, even when only a high-numbered slot survives.
    private readonly SortedDictionary<int, string> _nicSlots = new();
    private ThroughputRangeOption _selectedRange;

    public ThroughputViewModel(ILocalizer localizer)
    {
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        Ranges = new[]
        {
            new ThroughputRangeOption(TimeSpan.FromSeconds(30), "Throughput.Range.30s", _loc),
            new ThroughputRangeOption(TimeSpan.FromMinutes(1), "Throughput.Range.1m", _loc),
            new ThroughputRangeOption(TimeSpan.FromMinutes(5), "Throughput.Range.5m", _loc),
            new ThroughputRangeOption(TimeSpan.FromMinutes(10), "Throughput.Range.10m", _loc),
            new ThroughputRangeOption(TimeSpan.FromHours(1), "Throughput.Range.1h", _loc),
            new ThroughputRangeOption(TimeSpan.FromHours(6), "Throughput.Range.6h", _loc),
            new ThroughputRangeOption(TimeSpan.FromHours(24), "Throughput.Range.24h", _loc),
        };
        _selectedRange = Ranges[1];
        _locHandler = (_, _) => OnLanguageChanged();
        _loc.PropertyChanged += _locHandler;
    }

    public IReadOnlyList<ThroughputRangeOption> Ranges { get; }

    public ThroughputRangeOption SelectedRange
    {
        get => _selectedRange;
        set
        {
            // WPF selectors may push null while their items are re-templated.
            if (value is not null && SetProperty(ref _selectedRange, value))
                Rebuild();
        }
    }

    /// <summary>The individual samples of the last 10 minutes, oldest first.</summary>
    public IReadOnlyList<ThroughputSample> History => _history.Raw;

    public ThroughputChart ReceivedChart { get; private set; } = ThroughputChart.Empty;
    public ThroughputChart SentChart { get; private set; } = ThroughputChart.Empty;
    public IReadOnlyList<ThroughputLegendItem> Legend { get; private set; } = Array.Empty<ThroughputLegendItem>();

    /// <summary>True when the visible range contains at least one measured interval.</summary>
    public bool HasData => ReceivedChart.HasData;

    public string TotalReceivedText => RateOrNotMeasured(Latest?.Total?.ReceivedBitsPerSecond);
    public string TotalSentText => RateOrNotMeasured(Latest?.Total?.SentBitsPerSecond);

    public string ReceivedAxisMaxText => DisplayFormat.BitRate(ReceivedChart.MaxBitsPerSecond);
    public string ReceivedAxisMidText => DisplayFormat.BitRate(ReceivedChart.MaxBitsPerSecond / 2);
    public string SentAxisMaxText => DisplayFormat.BitRate(SentChart.MaxBitsPerSecond);
    public string SentAxisMidText => DisplayFormat.BitRate(SentChart.MaxBitsPerSecond / 2);

    public string RangeStartText => string.Format(CultureInfo.InvariantCulture, _loc.Get("Throughput.Ago"), _selectedRange.Label);

    /// <summary>For the longer ranges: how much time one point averages. Empty otherwise.</summary>
    public string ResolutionText => ThroughputHistory.BucketLength(_selectedRange.Range) is { } length
        ? string.Format(CultureInfo.InvariantCulture, _loc.Get("Throughput.Resolution"), length.TotalSeconds)
        : string.Empty;

    private ThroughputSample? Latest => History.Count > 0 ? History[^1] : null;

    /// <summary>The NIC's rate in the latest interval, or null when it was not measured.</summary>
    public ThroughputRate? LatestRate(string nicName)
        => Latest is { } s && s.PerNic.TryGetValue(nicName, out ThroughputRate rate) ? rate : null;

    /// <summary>Tells the sampler how often snapshots are expected.</summary>
    public void SetUpdateInterval(TimeSpan interval) => _sampler.SetUpdateInterval(interval);

    /// <summary>Feeds the newest snapshot (see <see cref="ThroughputSampler.Add"/>).</summary>
    public void Update(ServiceSnapshot snapshot, IReadOnlySet<string> virtualNics)
    {
        if (_sampler.Add(snapshot, virtualNics) is not { } sample) return;

        _history.Add(sample with { TimestampUtc = snapshot.TimestampUtc });
        UpdateNicSlots(sample);
        Rebuild();
    }

    /// <summary>Frees the slots of NICs that left the history, then gives new NICs the lowest free ones.</summary>
    private void UpdateNicSlots(ThroughputSample newest)
    {
        // The whole history, not the selected range: switching to a short range must not lose a color.
        IReadOnlySet<string> retained = _history.NicNames();
        foreach (int slot in _nicSlots.Where(pair => !retained.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
            _nicSlots.Remove(slot);

        var assigned = _nicSlots.Values.ToHashSet(StringComparer.Ordinal);
        int free = 0;
        foreach (string name in newest.PerNic.Keys)
        {
            if (!assigned.Add(name)) continue;
            while (_nicSlots.ContainsKey(free)) free++;
            _nicSlots.Add(free++, name);
        }
    }

    private void Rebuild()
    {
        IReadOnlyList<ThroughputSample> samples = _history.For(_selectedRange.Range);
        TimeSpan start = (Latest?.Time ?? TimeSpan.Zero) - _selectedRange.Range;
        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (ThroughputSample sample in samples)
            if (sample.Time >= start) visible.UnionWith(sample.PerNic.Keys);
        var nics = new List<(int Slot, string Name)>();
        foreach ((int slot, string name) in _nicSlots)
            if (visible.Contains(name)) nics.Add((slot, name));

        ReceivedChart = BuildChart(samples, nics, r => r.ReceivedBitsPerSecond);
        SentChart = BuildChart(samples, nics, r => r.SentBitsPerSecond);
        Legend = nics
            .Select(n => new ThroughputLegendItem(n.Slot, n.Name, FormatRate(_loc, LatestRate(n.Name))))
            .Prepend(new ThroughputLegendItem(ChartSeries.TotalSlot, _loc.Get("Throughput.Total"), FormatRate(_loc, Latest?.Total)))
            .ToList();
        OnPropertyChanged(string.Empty); // every derived property changed
    }

    private ThroughputChart BuildChart(
        IReadOnlyList<ThroughputSample> samples, IReadOnlyList<(int Slot, string Name)> nics, Func<ThroughputRate, double> direction)
    {
        // The total is drawn last, on top of the NIC lines.
        var lines = nics
            .Select(n => (n.Slot, (Func<ThroughputSample, double?>)(s =>
                s.PerNic.TryGetValue(n.Name, out ThroughputRate rate) ? direction(rate) : null)))
            .Append((ChartSeries.TotalSlot, s => s.Total is { } total ? direction(total) : null))
            .ToList();
        var names = nics.ToDictionary(n => n.Slot, n => n.Name);
        string totalName = _loc.Get("Throughput.Total");
        return ThroughputChart.Build(samples, _selectedRange.Range, lines,
            (s, slot) => slot == ChartSeries.TotalSlot ? s.IsTotalPartial : s.PartialNics.Contains(names[slot]),
            slot => slot == ChartSeries.TotalSlot ? totalName : names[slot],
            ThroughputHistory.BucketLength(_selectedRange.Range));
    }

    /// <summary>Both directions of a measured rate, or the localized "not measured".</summary>
    internal static string FormatRate(ILocalizer loc, ThroughputRate? rate) => rate is { } r
        ? string.Format(CultureInfo.InvariantCulture, loc.Get("Throughput.RateFormat"),
            DisplayFormat.BitRate(r.ReceivedBitsPerSecond), DisplayFormat.BitRate(r.SentBitsPerSecond))
        : loc.Get("Value.NotMeasured");

    private string RateOrNotMeasured(double? bitsPerSecond)
        => bitsPerSecond is { } bps ? DisplayFormat.BitRate(bps) : _loc.Get("Value.NotMeasured");

    private void OnLanguageChanged()
    {
        foreach (ThroughputRangeOption option in Ranges) option.RaiseLabelChanged();
        Rebuild();
    }

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
