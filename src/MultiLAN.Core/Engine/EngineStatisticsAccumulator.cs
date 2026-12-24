namespace MultiLAN.Core.Engine;

/// <summary>
/// Carries cumulative connection statistics across <see cref="ConnectionEngine"/>
/// rebuilds (VELO-60, docs/adr/0015). The service session disposes an engine whenever
/// the NIC binding set changes; without an accumulator the session's reported statistics
/// would reset to zero on every rebuild, hiding the bytes, attempts and failures the
/// session actually accumulated.
///
/// What is carried and what is explicitly reset (the honest boundary):
/// <list type="bullet">
/// <item><b>Carried (cumulative, additive):</b> per-NIC connect attempts, closed/failed/
///   cancelled counts, bytes sent/received, connect-latency samples (count/sum/max —
///   merged exactly, never by re-averaging averages), TCP RTT samples (count/sum, likewise)
///   and the totals derived from them.
///   Failure details are carried too, with their connection ids remapped into a
///   session-wide space (each engine numbers its connections from 1), capped at the
///   most recent <see cref="MaxCarriedFailures"/> entries.</item>
/// <item><b>Reset (cannot be carried):</b> the live gauges <see cref="EngineStatistics.Established"/>
///   and <see cref="EngineStatistics.Pending"/> — a disposed engine's connections are
///   closed by the dispose itself, so those gauges always describe the <b>current</b>
///   engine only. Per-NIC address/interface fields of carried rows come from the latest
///   known binding; once the NIC is back in the binding set the current engine's values
///   win.</item>
/// <item><b>Never double-counted:</b> <see cref="Capture"/> is called exactly once per
///   disposed engine (the session disposes each engine instance once), and
///   <see cref="Merge"/> is pure — repeated snapshots never accumulate.</item>
/// </list>
///
/// A connection still mid-open when its engine is disposed keeps its attempts (a
/// historical fact) but its final outcome belongs to the disposed engine and is not
/// re-captured — documented as an accepted accounting boundary, not fabricated.
///
/// No sensitive data: NIC names, counters, timestamps and failure reasons only — the
/// same content an <see cref="ConnectionEngine"/> snapshot already exposes. Thread-safe:
/// every public method is guarded by a single lock; the work under it is bounded by the
/// NIC count and the carried-failure cap.
/// </summary>
public sealed class EngineStatisticsAccumulator
{
    /// <summary>
    /// Upper bound of carried failure details (most recent kept). Cumulative counters
    /// are unbounded (they are a handful of numbers per NIC); the detail list is capped
    /// so a long-running service with many rebuilds cannot grow it without limit.
    /// </summary>
    public const int MaxCarriedFailures = 512;

    private readonly object _lock = new();

    private bool _hasHistory;
    private int _idOffset; // connection ids consumed by captured engines (failure-id remapping)
    private int _carriedTotalConnections;
    private int _carriedClosed;
    private int _carriedFailed;
    private int _carriedCancelled;
    private long _carriedBytesSent;
    private long _carriedBytesReceived;
    private long _carriedLatencySamples;
    private double _carriedLatencySumMs;
    private double _carriedMaxLatencyMs = double.NegativeInfinity;
    private long _carriedTcpRttSamples;
    private double _carriedTcpRttSumMs;
    private readonly Dictionary<string, CarriedNic> _carriedNics = new(StringComparer.Ordinal);
    private readonly List<string> _carriedNicOrder = new(); // first-carry order: stable merged output
    private readonly List<ConnectionFailureInfo> _carriedFailures = new();

    /// <summary>True once at least one engine snapshot has been captured.</summary>
    public bool HasHistory
    {
        get { lock (_lock) return _hasHistory; }
    }

    /// <summary>
    /// Captures the final snapshot of one engine that is being disposed. Call this
    /// <b>exactly once per engine instance</b> (after its dispose completed, so
    /// connections that were open at rebuild time are already recorded as closed).
    /// Capturing the same engine twice would double-count — the session owns this
    /// invariant.
    /// </summary>
    public void Capture(EngineStatistics completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        lock (_lock)
        {
            // Failure ids are engine-local (every engine numbers from 1): remap them into
            // the session-wide space so carried and current failures can never collide.
            foreach (ConnectionFailureInfo failure in completed.Failures)
            {
                _carriedFailures.Add(new ConnectionFailureInfo
                {
                    ConnectionId = failure.ConnectionId + _idOffset,
                    NicName = failure.NicName,
                    Reason = failure.Reason,
                });
            }
            if (_carriedFailures.Count > MaxCarriedFailures)
                _carriedFailures.RemoveRange(0, _carriedFailures.Count - MaxCarriedFailures);

            // TotalConnections equals the highest connection id the engine assigned, so
            // advancing the offset here keeps every future engine's ids disjoint.
            _idOffset += completed.TotalConnections;
            _carriedTotalConnections += completed.TotalConnections;
            _carriedClosed += completed.Closed;
            _carriedFailed += completed.Failed;
            _carriedCancelled += completed.Cancelled;
            _carriedBytesSent += completed.TotalBytesSent;
            _carriedBytesReceived += completed.TotalBytesReceived;

            AddLatencySamplesLocked(completed.ConnectLatencySamples, completed.AverageConnectLatency, completed.MaxConnectLatency);
            _carriedTcpRttSamples += completed.TcpRttSamples;
            _carriedTcpRttSumMs += SampleSumMs(completed.TcpRttSamples, completed.AverageTcpRtt);

            foreach (NicStatistics nic in completed.PerNic)
            {
                if (string.IsNullOrWhiteSpace(nic.NicName)) continue;
                if (!_carriedNics.TryGetValue(nic.NicName, out CarriedNic? carried))
                {
                    carried = new CarriedNic { NicName = nic.NicName };
                    _carriedNics[nic.NicName] = carried;
                    _carriedNicOrder.Add(nic.NicName);
                }

                // Last known binding identity: wins over nothing, loses to a current-engine row.
                carried.LocalAddress = nic.LocalAddress;
                carried.InterfaceIndex = nic.InterfaceIndex;

                carried.Attempts += nic.ConnectAttempts;
                carried.Closed += nic.ConnectionsClosed;
                carried.Failed += nic.ConnectionsFailed;
                carried.Cancelled += nic.ConnectionsCancelled;
                carried.BytesSent += nic.BytesSent;
                carried.BytesReceived += nic.BytesReceived;

                if (nic.ConnectLatencySamples > 0 && nic.AverageConnectLatency is { } avg)
                {
                    carried.LatencySamples += nic.ConnectLatencySamples;
                    carried.LatencySumMs += nic.ConnectLatencySamples * avg.TotalMilliseconds;
                    if (nic.MaxConnectLatency is { } max && max.TotalMilliseconds > carried.MaxLatencyMs)
                        carried.MaxLatencyMs = max.TotalMilliseconds;
                }

                carried.TcpRttSamples += nic.TcpRttSamples;
                carried.TcpRttSumMs += SampleSumMs(nic.TcpRttSamples, nic.AverageTcpRtt);
            }

            _hasHistory = true;
        }
    }

    /// <summary>
    /// Merges the carried history into a current engine snapshot (pure — the accumulator
    /// state is not modified, so callers may snapshot repeatedly). The result keeps the
    /// current snapshot's strategy/timestamp and its live gauges, sums every cumulative
    /// counter, lists carried-only NICs (removed from the binding set) after the current
    /// rows with their last known identity, and prepends the carried failure details.
    /// </summary>
    public EngineStatistics Merge(EngineStatistics current)
    {
        ArgumentNullException.ThrowIfNull(current);
        lock (_lock)
        {
            if (!_hasHistory) return current;

            var rows = new List<NicStatistics>(current.PerNic.Count + _carriedNicOrder.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (NicStatistics row in current.PerNic)
            {
                _carriedNics.TryGetValue(row.NicName, out CarriedNic? carried);
                rows.Add(MergeRow(row, carried));
                seen.Add(row.NicName);
            }
            foreach (string name in _carriedNicOrder)
            {
                if (seen.Contains(name)) continue;
                rows.Add(CarriedOnlyRow(_carriedNics[name]));
            }

            // Latency: merge carried and current samples exactly (count-weighted), never
            // by averaging the two averages.
            long samples = _carriedLatencySamples + current.ConnectLatencySamples;
            double sumMs = _carriedLatencySumMs + SampleSumMs(current.ConnectLatencySamples, current.AverageConnectLatency);
            double maxMs = Math.Max(_carriedMaxLatencyMs, current.MaxConnectLatency?.TotalMilliseconds ?? double.NegativeInfinity);
            if (double.IsNegativeInfinity(maxMs)) maxMs = 0; // no samples anywhere

            TimeSpan? averageTcpRtt = MergeAverage(
                _carriedTcpRttSamples, _carriedTcpRttSumMs,
                current.TcpRttSamples, current.AverageTcpRtt,
                out int tcpRttSamples);

            // Failure ids: carried details were remapped into the session-wide space at
            // capture time; the current engine's ids are still engine-local (from 1), so
            // they are shifted past the carried total here — every id in the merged
            // report is unique across generations and stable across repeated merges.
            var failures = new List<ConnectionFailureInfo>(_carriedFailures.Count + current.Failures.Count);
            failures.AddRange(_carriedFailures); // older engines first (chronological)
            foreach (ConnectionFailureInfo failure in current.Failures)
            {
                failures.Add(new ConnectionFailureInfo
                {
                    ConnectionId = failure.ConnectionId + _carriedTotalConnections,
                    NicName = failure.NicName,
                    Reason = failure.Reason,
                });
            }

            return new EngineStatistics
            {
                GeneratedAtUtc = current.GeneratedAtUtc,
                Strategy = current.Strategy,
                PerNic = rows,
                TotalConnections = _carriedTotalConnections + current.TotalConnections,
                Pending = current.Pending, // live gauge: current engine only
                Established = current.Established, // live gauge: current engine only
                Closed = _carriedClosed + current.Closed,
                Failed = _carriedFailed + current.Failed,
                Cancelled = _carriedCancelled + current.Cancelled,
                TotalBytesSent = _carriedBytesSent + current.TotalBytesSent,
                TotalBytesReceived = _carriedBytesReceived + current.TotalBytesReceived,
                AverageConnectLatency = samples > 0 ? TimeSpan.FromMilliseconds(sumMs / samples) : null,
                MaxConnectLatency = samples > 0 ? TimeSpan.FromMilliseconds(maxMs) : null,
                ConnectLatencySamples = checked((int)Math.Min(samples, int.MaxValue)),
                AverageTcpRtt = averageTcpRtt,
                TcpRttSamples = tcpRttSamples,
                Failures = failures,
            };
        }
    }

    private static double SampleSumMs(int samples, TimeSpan? average) =>
        samples > 0 && average is { } avg ? samples * avg.TotalMilliseconds : 0;

    private static NicStatistics MergeRow(NicStatistics current, CarriedNic? carried)
    {
        if (carried is null) return current; // nothing carried for this NIC: pass through

        TimeSpan? average = MergeAverage(
            carried.LatencySamples, carried.LatencySumMs,
            current.ConnectLatencySamples, current.AverageConnectLatency,
            out int mergedSamples);
        TimeSpan? averageTcpRtt = MergeAverage(
            carried.TcpRttSamples, carried.TcpRttSumMs,
            current.TcpRttSamples, current.AverageTcpRtt,
            out int tcpRttSamples);
        double maxMs = Math.Max(
            carried.LatencySamples > 0 ? carried.MaxLatencyMs : double.NegativeInfinity,
            current.MaxConnectLatency?.TotalMilliseconds ?? double.NegativeInfinity);

        return new NicStatistics
        {
            // Current-engine values win for identity and live gauges; everything
            // cumulative is the sum of both generations.
            NicName = current.NicName,
            LocalAddress = current.LocalAddress.Length > 0 ? current.LocalAddress : carried.LocalAddress,
            InterfaceIndex = current.InterfaceIndex != 0 ? current.InterfaceIndex : carried.InterfaceIndex,
            ConnectionsEstablished = current.ConnectionsEstablished,
            ConnectionsClosed = current.ConnectionsClosed + carried.Closed,
            ConnectionsFailed = current.ConnectionsFailed + carried.Failed,
            ConnectionsCancelled = current.ConnectionsCancelled + carried.Cancelled,
            ConnectAttempts = current.ConnectAttempts + carried.Attempts,
            BytesSent = current.BytesSent + carried.BytesSent,
            BytesReceived = current.BytesReceived + carried.BytesReceived,
            AverageConnectLatency = average,
            MaxConnectLatency = average is not null && !double.IsNegativeInfinity(maxMs)
                ? TimeSpan.FromMilliseconds(maxMs)
                : null,
            ConnectLatencySamples = mergedSamples,
            AverageTcpRtt = averageTcpRtt,
            TcpRttSamples = tcpRttSamples,
        };
    }

    private static NicStatistics CarriedOnlyRow(CarriedNic carried) => new()
    {
        NicName = carried.NicName,
        LocalAddress = carried.LocalAddress,
        InterfaceIndex = carried.InterfaceIndex,
        ConnectionsEstablished = 0, // no live engine carries connections on a removed NIC
        ConnectionsClosed = carried.Closed,
        ConnectionsFailed = carried.Failed,
        ConnectionsCancelled = carried.Cancelled,
        ConnectAttempts = carried.Attempts,
        BytesSent = carried.BytesSent,
        BytesReceived = carried.BytesReceived,
        AverageConnectLatency = carried.LatencySamples > 0
            ? TimeSpan.FromMilliseconds(carried.LatencySumMs / carried.LatencySamples)
            : null,
        MaxConnectLatency = carried.LatencySamples > 0
            ? TimeSpan.FromMilliseconds(Math.Max(carried.MaxLatencyMs, 0))
            : null,
        ConnectLatencySamples = checked((int)Math.Min(carried.LatencySamples, int.MaxValue)),
        AverageTcpRtt = carried.TcpRttSamples > 0
            ? TimeSpan.FromMilliseconds(carried.TcpRttSumMs / carried.TcpRttSamples)
            : null,
        TcpRttSamples = checked((int)Math.Min(carried.TcpRttSamples, int.MaxValue)),
    };

    /// <summary>Count-weighted average of a carried and a current sample set (connect latency or TCP RTT).</summary>
    private static TimeSpan? MergeAverage(
        long carriedSamples, double carriedSumMs,
        int currentSamples, TimeSpan? currentAverage,
        out int mergedSamples)
    {
        long samples = carriedSamples + currentSamples;
        double sumMs = carriedSumMs + SampleSumMs(currentSamples, currentAverage);
        mergedSamples = checked((int)Math.Min(samples, int.MaxValue));
        if (samples <= 0) return null;
        return TimeSpan.FromMilliseconds(sumMs / samples);
    }

    private void AddLatencySamplesLocked(int samples, TimeSpan? average, TimeSpan? max)
    {
        if (samples <= 0 || average is not { } avg) return;
        _carriedLatencySamples += samples;
        _carriedLatencySumMs += samples * avg.TotalMilliseconds;
        if (max is { } maxLatency && maxLatency.TotalMilliseconds > _carriedMaxLatencyMs)
            _carriedMaxLatencyMs = maxLatency.TotalMilliseconds;
    }

    private sealed class CarriedNic
    {
        public required string NicName { get; init; }
        public string LocalAddress { get; set; } = string.Empty;
        public int InterfaceIndex { get; set; }
        public int Attempts;
        public int Closed;
        public int Failed;
        public int Cancelled;
        public long BytesSent;
        public long BytesReceived;
        public long LatencySamples;
        public double LatencySumMs;
        public double MaxLatencyMs;
        public long TcpRttSamples;
        public double TcpRttSumMs;
    }
}
