using MultiLAN.Core.Net;

namespace MultiLAN.Core.Balancing;

/// <summary>
/// Runtime-feedback NIC selector for the <see cref="LoadBalancingStrategy.Adaptive"/>
/// strategy. It keeps a smoothed, aggregate observation per NIC — link-speed weight,
/// connect success ratio, connect latency and recent throughput — feeds them into a
/// normalized composite score, and picks the NIC for each new connection from that score
/// combined with the NIC's current active load.
///
/// Design constraints from the Phase 2 ADRs and the issue:
/// <list type="bullet">
/// <item>Only <b>new</b> connections are (re)distributed; an established connection is
///   never migrated — the balancer has no handle on live connections, it only answers
///   "which NIC for the next open?".</item>
/// <item>Oscillation is damped three ways: EWMA smoothing of observations, a hysteresis
///   margin that keeps the incumbent NIC unless a challenger clearly wins, and a bounded
///   exploration slot so a recovering NIC is retried instead of being starved.</item>
/// <item>Safe, deterministic fallback for missing/abnormal data: unobserved metrics use
///   neutral/optimistic priors (so new NICs are explored), and if <i>every</i> candidate is
///   unhealthy it still returns a deterministic least-active NIC — connections are never
///   starved indefinitely.</item>
/// <item>No credentials, TLS plaintext or payload bytes enter the decision — only aggregate
///   NIC metrics (counts, latency, byte totals).</item>
/// </list>
///
/// Thread-safe: the engine opens connections concurrently, so every mutating and reading
/// method is guarded by a single lock. The arithmetic under the lock is cheap and bounded
/// by the NIC count.
/// </summary>
public sealed class AdaptiveNicBalancer
{
    private readonly IReadOnlyList<NicBinding> _nics;
    private readonly Dictionary<string, int> _indexByName;
    private readonly AdaptiveBalancerOptions _opt;
    private readonly double _weightSum;

    private readonly double[] _linkWeight;    // current link-speed weight, >= 1
    private readonly double[] _tputEwma;      // smoothed bytes/sec; NaN until first sample
    private readonly double[] _latEwmaMs;     // smoothed connect latency ms; NaN until first sample
    private readonly double[] _successEwma;   // smoothed success ratio [0,1]; NaN until first result
    private readonly int[] _connectResults;   // successes + failures observed
    private readonly int[] _selections;       // times this NIC was selected (exploration balancing)

    private readonly object _lock = new();
    private long _selectionCounter;
    private int _incumbent = -1;

    public AdaptiveNicBalancer(
        IReadOnlyList<NicBinding> nics,
        AdaptiveBalancerOptions? options = null,
        IReadOnlyDictionary<string, long>? linkSpeeds = null)
    {
        ArgumentNullException.ThrowIfNull(nics);
        if (nics.Count == 0)
            throw new ArgumentException("At least one NIC binding is required.", nameof(nics));

        _opt = options ?? new AdaptiveBalancerOptions();
        if (_opt.SmoothingFactor is not (> 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(options), "SmoothingFactor must be in (0, 1].");
        if (!double.IsFinite(_opt.HysteresisMargin))
            throw new ArgumentOutOfRangeException(nameof(options), "HysteresisMargin must be finite.");
        if (_opt.ExplorationInterval < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "ExplorationInterval must be >= 0.");
        if (_opt.MinSamplesForHealth < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MinSamplesForHealth must be >= 0.");
        if (_opt.UnhealthySuccessThreshold is not (>= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(options), "UnhealthySuccessThreshold must be in [0, 1].");

        _weightSum = _opt.WeightHeadroom + _opt.WeightThroughput + _opt.WeightLatency + _opt.WeightSuccess;
        if (!double.IsFinite(_weightSum) || _weightSum <= 0 ||
            _opt.WeightHeadroom < 0 || _opt.WeightThroughput < 0 ||
            _opt.WeightLatency < 0 || _opt.WeightSuccess < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Score weights must be non-negative with a finite, positive sum.");

        _nics = nics;
        _indexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        _linkWeight = new double[nics.Count];
        _tputEwma = new double[nics.Count];
        _latEwmaMs = new double[nics.Count];
        _successEwma = new double[nics.Count];
        _connectResults = new int[nics.Count];
        _selections = new int[nics.Count];

        for (int i = 0; i < nics.Count; i++)
        {
            // Names are the engine's per-NIC identity (unique per binding set); last wins
            // defensively if a caller passes duplicates.
            _indexByName[nics[i].NicName] = i;
            _tputEwma[i] = double.NaN;
            _latEwmaMs[i] = double.NaN;
            _successEwma[i] = double.NaN;
        }
        UpdateLinkSpeeds(linkSpeeds);
    }

    internal void UpdateLinkSpeeds(IReadOnlyDictionary<string, long>? speeds)
    {
        lock (_lock)
        {
            for (int i = 0; i < _nics.Count; i++)
                _linkWeight[i] = Math.Max(1, speeds?.GetValueOrDefault(_nics[i].NicName) ?? 1);
        }
    }

    /// <summary>
    /// Records the outcome of a connect attempt on <paramref name="nic"/>: updates the
    /// smoothed success ratio and, on success, the smoothed connect latency. Unknown NIC
    /// names are ignored (defensive; the engine only feeds its own bindings).
    /// </summary>
    public void RecordConnectResult(NicBinding nic, bool success, TimeSpan? connectLatency)
    {
        ArgumentNullException.ThrowIfNull(nic);
        lock (_lock)
        {
            if (!_indexByName.TryGetValue(nic.NicName, out int i)) return;
            _connectResults[i]++;
            UpdateEwma(_successEwma, i, success ? 1.0 : 0.0);
            if (success && connectLatency is { } lat && lat >= TimeSpan.Zero)
                UpdateEwma(_latEwmaMs, i, lat.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Records a recent-throughput sample (bytes/sec) for <paramref name="nic"/>, e.g.
    /// computed from a closed connection's transferred bytes over its lifetime. Negative or
    /// non-finite samples are ignored. Unknown NIC names are ignored.
    /// </summary>
    public void RecordThroughput(NicBinding nic, double bytesPerSecond)
    {
        ArgumentNullException.ThrowIfNull(nic);
        if (double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond) || bytesPerSecond < 0)
            return;
        lock (_lock)
        {
            if (!_indexByName.TryGetValue(nic.NicName, out int i)) return;
            UpdateEwma(_tputEwma, i, bytesPerSecond);
        }
    }

    /// <summary>
    /// Selects the NIC for the next connection open. <paramref name="activeByBinding"/> is
    /// the engine's live active-connection count per NIC, index-aligned with the binding
    /// list this balancer was constructed with. <paramref name="tried"/> are NICs already
    /// attempted for the current connection (preferred to avoid); if every NIC has been
    /// tried the selection cycles over all of them so a retry still gets a NIC.
    /// </summary>
    public NicBinding Select(IReadOnlyList<int> activeByBinding, IReadOnlyCollection<NicBinding>? tried = null)
    {
        ArgumentNullException.ThrowIfNull(activeByBinding);
        if (activeByBinding.Count != _nics.Count)
            throw new ArgumentException("activeByBinding must be index-aligned with the NIC bindings.", nameof(activeByBinding));

        HashSet<string>? triedNames = null;
        if (tried is { Count: > 0 })
        {
            triedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (NicBinding t in tried) triedNames.Add(t.NicName);
        }

        lock (_lock)
        {
            // Untried candidates first; if all were tried, cycle over every NIC (never
            // return nothing — a retry must still get a NIC).
            var candidates = new List<int>(_nics.Count);
            for (int i = 0; i < _nics.Count; i++)
                if (triedNames is null || !triedNames.Contains(_nics[i].NicName)) candidates.Add(i);
            if (candidates.Count == 0)
                for (int i = 0; i < _nics.Count; i++) candidates.Add(i);

            // Prefer healthy candidates; fall back to the full set only if all are unhealthy.
            var healthy = candidates.Where(i => !IsUnhealthy(i)).ToList();
            bool allUnhealthy = healthy.Count == 0;
            List<int> pool = allUnhealthy ? candidates : healthy;

            _selectionCounter++;
            int chosen;

            if (allUnhealthy)
            {
                // Safe deterministic fallback: least active, ties by lowest index. Guarantees
                // forward progress even when every NIC looks bad.
                chosen = LeastActive(pool, activeByBinding);
            }
            else if (_opt.ExplorationInterval > 0 && _selectionCounter % _opt.ExplorationInterval == 0)
            {
                // Bounded exploration: retry the least-sampled NIC so a recovering one is not
                // starved by a currently-higher-scoring peer.
                chosen = LeastSampled(pool);
            }
            else
            {
                double[] scores = ComputeScores(pool, activeByBinding);
                chosen = ArgMax(pool, scores);

                // Hysteresis: stay on the incumbent unless the challenger beats it by the
                // configured margin. Keyed on index so it only applies while the incumbent
                // is still a candidate.
                if (_incumbent >= 0 && chosen != _incumbent && pool.Contains(_incumbent))
                {
                    int incumbentPos = pool.IndexOf(_incumbent);
                    int chosenPos = pool.IndexOf(chosen);
                    if (scores[chosenPos] - scores[incumbentPos] <= _opt.HysteresisMargin)
                        chosen = _incumbent;
                }
            }

            // The incumbent is the last NIC actually selected, whichever branch chose it
            // (score, exploration or all-unhealthy fallback). This is intentional: a NIC
            // picked by an exploration probe becomes the hysteresis baseline for the next
            // score-based selection, so a NIC just confirmed good is not immediately churned
            // away from. Deterministic and harmless either way.
            _incumbent = chosen;
            _selections[chosen]++;
            return _nics[chosen];
        }
    }

    /// <summary>
    /// Diagnostics snapshot of the smoothed per-NIC state and the score each NIC would get
    /// for the supplied active-connection assumption (all zero if omitted). Scores are
    /// computed over the full NIC set, independent of hysteresis/exploration.
    /// </summary>
    public IReadOnlyList<AdaptiveNicScore> Snapshot(IReadOnlyList<int>? activeByBinding = null)
    {
        int[] active;
        if (activeByBinding is null)
        {
            active = new int[_nics.Count];
        }
        else
        {
            if (activeByBinding.Count != _nics.Count)
                throw new ArgumentException("activeByBinding must be index-aligned with the NIC bindings.", nameof(activeByBinding));
            active = activeByBinding.ToArray();
        }

        lock (_lock)
        {
            var all = new List<int>(_nics.Count);
            for (int i = 0; i < _nics.Count; i++) all.Add(i);
            double[] scores = ComputeScores(all, active);

            var result = new List<AdaptiveNicScore>(_nics.Count);
            for (int pos = 0; pos < all.Count; pos++)
            {
                int i = all[pos];
                result.Add(new AdaptiveNicScore
                {
                    NicName = _nics[i].NicName,
                    Score = scores[pos],
                    LinkSpeedWeight = _linkWeight[i],
                    ActiveConnections = active[i],
                    SmoothedThroughputBytesPerSecond = double.IsNaN(_tputEwma[i]) ? null : _tputEwma[i],
                    SmoothedConnectLatencyMs = double.IsNaN(_latEwmaMs[i]) ? null : _latEwmaMs[i],
                    SmoothedSuccessRatio = double.IsNaN(_successEwma[i]) ? null : _successEwma[i],
                    ConnectResults = _connectResults[i],
                    Healthy = !IsUnhealthy(i),
                });
            }
            return result;
        }
    }

    // --- scoring -------------------------------------------------------------

    /// <summary>
    /// Computes the composite score in [0, 1] for each index in <paramref name="pool"/>
    /// (1 = most preferred). Every signal is normalized across the pool; unobserved signals
    /// use neutral/optimistic priors so a new NIC is explored rather than penalized. Must be
    /// called under <see cref="_lock"/>.
    /// </summary>
    private double[] ComputeScores(List<int> pool, IReadOnlyList<int> active)
    {
        int n = pool.Count;
        var scores = new double[n];
        if (n == 1) { scores[0] = 1.0; return scores; }

        // Relative load = active / link-speed weight; least-loaded (most headroom) scores 1.
        var load = new double[n];
        double minLoad = double.PositiveInfinity, maxLoad = double.NegativeInfinity;
        for (int k = 0; k < n; k++)
        {
            int i = pool[k];
            load[k] = active[i] / _linkWeight[i];
            minLoad = Math.Min(minLoad, load[k]);
            maxLoad = Math.Max(maxLoad, load[k]);
        }

        // Throughput: higher is better, normalized by the pool max of sampled NICs.
        double maxTput = double.NegativeInfinity;
        bool anyTput = false;
        for (int k = 0; k < n; k++)
        {
            double v = _tputEwma[pool[k]];
            if (!double.IsNaN(v)) { anyTput = true; maxTput = Math.Max(maxTput, v); }
        }

        // Latency: lower is better, normalized across sampled NICs.
        double minLat = double.PositiveInfinity, maxLat = double.NegativeInfinity;
        for (int k = 0; k < n; k++)
        {
            double v = _latEwmaMs[pool[k]];
            if (!double.IsNaN(v)) { minLat = Math.Min(minLat, v); maxLat = Math.Max(maxLat, v); }
        }

        for (int k = 0; k < n; k++)
        {
            int i = pool[k];

            double headroom = maxLoad > minLoad ? (maxLoad - load[k]) / (maxLoad - minLoad) : 1.0;

            double tput;
            if (!anyTput || maxTput <= 0) tput = 0.5;                       // no signal → neutral
            else tput = double.IsNaN(_tputEwma[i]) ? 0.5 : _tputEwma[i] / maxTput;

            double lat;
            if (double.IsNaN(_latEwmaMs[i])) lat = 0.5;                     // unobserved → neutral
            else if (maxLat <= minLat) lat = 1.0;                           // all equal → no penalty
            else lat = (maxLat - _latEwmaMs[i]) / (maxLat - minLat);

            double success = double.IsNaN(_successEwma[i]) ? 1.0 : _successEwma[i]; // optimistic prior

            double raw = _opt.WeightHeadroom * headroom
                       + _opt.WeightThroughput * tput
                       + _opt.WeightLatency * lat
                       + _opt.WeightSuccess * success;
            scores[k] = raw / _weightSum;
        }
        return scores;
    }

    private bool IsUnhealthy(int i) =>
        _connectResults[i] >= _opt.MinSamplesForHealth
        && !double.IsNaN(_successEwma[i])
        && _successEwma[i] < _opt.UnhealthySuccessThreshold;

    private int LeastActive(List<int> pool, IReadOnlyList<int> active)
    {
        int best = pool[0];
        foreach (int i in pool)
            if (active[i] < active[best]) best = i;
        return best;
    }

    private int LeastSampled(List<int> pool)
    {
        int best = pool[0];
        foreach (int i in pool)
            if (_selections[i] < _selections[best]) best = i;
        return best;
    }

    private static int ArgMax(List<int> pool, double[] scores)
    {
        int bestPos = 0;
        for (int k = 1; k < pool.Count; k++)
            if (scores[k] > scores[bestPos]) bestPos = k;
        return pool[bestPos];
    }

    private void UpdateEwma(double[] series, int i, double sample)
    {
        series[i] = double.IsNaN(series[i])
            ? sample
            : _opt.SmoothingFactor * sample + (1 - _opt.SmoothingFactor) * series[i];
    }
}
