using MultiLAN.Core.Engine;
using MultiLAN.Presentation.Services;

namespace MultiLAN.Presentation.Throughput;

/// <summary>Measured transfer rate over one sampling interval, in bits per second.</summary>
public readonly record struct ThroughputRate(double ReceivedBitsPerSecond, double SentBitsPerSecond);

/// <summary>
/// The outcome of one sampling interval. "Not measured" is always explicit: a null
/// <see cref="Total"/>, or a NIC missing from <see cref="PerNic"/>. It is never a zero.
/// </summary>
/// <param name="Time">Monotonic time at the end of the interval.</param>
/// <param name="Total">
/// Sum of the physical NICs, or null unless there was at least one and every one was measured.
/// </param>
/// <param name="PerNic">Rates of the NICs that were measured, by NIC name.</param>
public sealed record ThroughputSample(
    TimeSpan Time, ThroughputRate? Total, IReadOnlyDictionary<string, ThroughputRate> PerNic)
{
    /// <summary>Snapshot time at the end of the interval, for display; geometry uses monotonic time.</summary>
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>Length of the measured interval; zero when nothing was measured.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// NICs measured during only part of a combined interval (see <see cref="ThroughputHistory"/>):
    /// their rate is the average of the measured part, and their line must show a break.
    /// </summary>
    public IReadOnlySet<string> PartialNics { get; init; } = NoNics;

    /// <summary>Same as <see cref="PartialNics"/>, for <see cref="Total"/>.</summary>
    public bool IsTotalPartial { get; init; }

    private static readonly IReadOnlySet<string> NoNics = new HashSet<string>();
}

/// <summary>
/// Turns the service's cumulative byte counters into measured rates by differencing
/// consecutive snapshots. An interval is reported only when both ends are known to belong to
/// the same counter generation; otherwise it is unmeasured and the newer snapshot becomes the
/// next baseline. A negative cumulative byte count on either end is an invalid reading: it
/// makes that NIC's interval unmeasured (and the sum incomplete) instead of a rate
/// difference. Not thread-safe: the dashboard feeds it from its dispatcher.
/// </summary>
public sealed class ThroughputSampler
{
    /// <summary>
    /// Snapshots closer than this (a manual refresh racing the poll) are skipped: the next one
    /// then measures the whole span, instead of a tiny divisor amplifying jitter into a spike.
    /// </summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Lower bound of <see cref="MaxInterval"/>.</summary>
    public static readonly TimeSpan MinMaxInterval = TimeSpan.FromSeconds(5);

    /// <summary>Allowed disagreement between the service's wall clock and our monotonic clock.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMilliseconds(250);

    // Uptime is reported in whole seconds and fetched in a separate request.
    private const double UptimeToleranceSeconds = 2;

    private static readonly IReadOnlyDictionary<string, ThroughputRate> NoRates =
        new Dictionary<string, ThroughputRate>();

    /// <summary>
    /// Longer spans (sleep, stalled polling) are missing data, not a rate. Follows the update
    /// interval, so that a slow one is not mistaken for a stall.
    /// </summary>
    public TimeSpan MaxInterval { get; private set; } = MinMaxInterval;

    /// <summary>Tells the sampler how often snapshots are expected.</summary>
    public void SetUpdateInterval(TimeSpan interval)
        => MaxInterval = interval * 2.5 > MinMaxInterval ? interval * 2.5 : MinMaxInterval;

    private ServiceSnapshot? _baseline;
    private TimeSpan? _lastTime;

    /// <summary>Feeds one snapshot.</summary>
    /// <param name="snapshot">The newest service snapshot.</param>
    /// <param name="virtualNics">
    /// Names of virtual/VPN adapters. Their traffic also crosses a physical NIC, so counting
    /// them would double-count it.
    /// </param>
    /// <returns>The interval's sample, or null when the snapshot adds no new interval.</returns>
    public ThroughputSample? Add(ServiceSnapshot snapshot, IReadOnlySet<string> virtualNics)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(virtualNics);

        TimeSpan now = snapshot.MonotonicTime;
        if (now <= _lastTime) return null; // re-applied or late snapshot

        if (!snapshot.HasLiveStatistics)
        {
            _baseline = null;
            return Unmeasured(now);
        }

        if (_baseline is not { } previous)
        {
            _baseline = snapshot;
            return Unmeasured(now);
        }

        EngineStatistics before = previous.Statistics!, after = snapshot.Statistics!;
        if (ReferenceEquals(before, after)) return null; // same reading, re-published

        // The service stamps the counters when it reads them, so its clock gives the most
        // accurate interval — but it is a wall clock, so it must agree with the monotonic one.
        TimeSpan elapsed = after.GeneratedAtUtc - before.GeneratedAtUtc;
        TimeSpan monotonic = now - previous.MonotonicTime;
        if (elapsed < MinInterval && monotonic < MinInterval) return null;

        _baseline = snapshot;
        if (elapsed < MinInterval
            || elapsed > MaxInterval
            || (elapsed - monotonic).Duration() > ClockTolerance
            || HasInvalidUptimeInterval(previous, snapshot, monotonic))
            return Unmeasured(now);

        return Measure(now, before, after, elapsed.TotalSeconds, virtualNics);
    }

    private ThroughputSample Measure(
        TimeSpan now, EngineStatistics before, EngineStatistics after, double seconds, IReadOnlySet<string> virtualNics)
    {
        Dictionary<string, NicStatistics> old = PhysicalByName(before, virtualNics);
        Dictionary<string, NicStatistics> current = PhysicalByName(after, virtualNics);
        var rates = new Dictionary<string, ThroughputRate>(StringComparer.Ordinal);
        double received = 0, sent = 0;

        foreach ((string name, NicStatistics nic) in current)
        {
            // No earlier reading, a negative counter, or a counter that went backwards (reset):
            // not measurable. A negative cumulative byte count is an invalid reading, not a rate
            // source: differencing it would invent traffic (-1 → 0 reads as one byte), and
            // long.MinValue → long.MaxValue would overflow the subtraction itself (it wraps to a
            // negative delta). Rejecting negatives also keeps the subtraction below overflow-free:
            // both ends are then in [0, long.MaxValue] and the current end is not the smaller.
            if (!old.TryGetValue(name, out NicStatistics? was)
                || nic.BytesReceived < 0 || nic.BytesSent < 0
                || was.BytesReceived < 0 || was.BytesSent < 0
                || nic.BytesReceived < was.BytesReceived
                || nic.BytesSent < was.BytesSent)
                continue;

            var rate = new ThroughputRate(
                (nic.BytesReceived - was.BytesReceived) * 8.0 / seconds,
                (nic.BytesSent - was.BytesSent) * 8.0 / seconds);
            rates[name] = rate;
            received += rate.ReceivedBitsPerSecond;
            sent += rate.SentBitsPerSecond;
        }

        // Nothing to measure (no NIC rows, or only virtual ones) is missing data, not 0 bps.
        if (rates.Count == 0) return Unmeasured(now);

        // A partial sum would understate the total while looking like a measurement.
        bool complete = rates.Count == current.Count && old.Keys.All(current.ContainsKey);
        _lastTime = now;
        return new ThroughputSample(now, complete ? new ThroughputRate(received, sent) : null, rates)
        {
            Duration = TimeSpan.FromSeconds(seconds),
        };
    }

    private ThroughputSample Unmeasured(TimeSpan now)
    {
        _lastTime = now;
        return new ThroughputSample(now, null, NoRates);
    }

    private static Dictionary<string, NicStatistics> PhysicalByName(EngineStatistics stats, IReadOnlySet<string> virtualNics)
    {
        var result = new Dictionary<string, NicStatistics>(StringComparer.Ordinal);
        foreach (NicStatistics nic in stats.PerNic)
            if (!virtualNics.Contains(nic.NicName))
                result.TryAdd(nic.NicName, nic);
        return result;
    }

    /// <summary>
    /// Counters alone cannot reveal a restart whose new counters already passed the old ones;
    /// an uptime that fell, or did not keep up with real time, can.
    /// </summary>
    private static bool HasInvalidUptimeInterval(ServiceSnapshot before, ServiceSnapshot after, TimeSpan elapsed)
    {
        if (before.ServiceUptimeSeconds is < 0 || after.ServiceUptimeSeconds is < 0)
            return true;

        return before.ServiceUptimeSeconds is { } old && after.ServiceUptimeSeconds is { } current
           && (current < old || current < old + elapsed.TotalSeconds - UptimeToleranceSeconds);
    }
}
