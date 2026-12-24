using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Health;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Engine;

/// <summary>
/// User-mode, NIC-aware connection engine (Phase 2 minimal implementation).
///
/// Reuses the Phase 1 building blocks — <see cref="ConnectionPlanner"/> for deterministic
/// NIC slot planning and <see cref="INicBoundConnector"/> (bind + IP_UNICAST_IF) for the
/// NIC-pinned socket — and adds what the later proxy/GUI layers need on top: cancellable
/// opens with bounded retries that prefer a different NIC, cancellable send/receive with
/// an optional operation timeout, and structured per-connection statistics with per-NIC
/// aggregation.
///
/// Scope boundaries (docs/adr/0003): established connections are never migrated to
/// another NIC mid-stream; the engine never changes routing or adapter configuration;
/// no WFP driver, no admin privileges, TCP only.
/// </summary>
public sealed class ConnectionEngine : IAsyncDisposable
{
    private readonly IReadOnlyList<NicBinding> _bindings;
    private readonly ConnectionPlanner _planner;
    private readonly AdaptiveNicBalancer? _adaptive;
    private readonly INicBoundConnector _connector;
    private readonly EngineOptions _options;
    private readonly NicHealthTracker? _health;
    private readonly ITcpRttSampler _rttSampler;

    private readonly object _planLock = new();
    private IReadOnlyList<NicBinding> _plan = Array.Empty<NicBinding>();
    private int _planCursor;

    private readonly int[] _activeByBinding;
    private readonly object _statisticsLock = new();
    private readonly List<ConnectionStatistics> _statistics = new();
    private readonly ConcurrentDictionary<EngineConnection, byte> _openConnections = new();
    private int _nextConnectionId;
    private volatile bool _disposed;

    /// <param name="health">
    /// Optional NIC health tracker (VELO-15). When set, new-connection selection skips
    /// NICs the tracker reports as not selectable (degraded/stopped), falling back to the
    /// full set when every NIC is excluded so connections are never starved; every connect
    /// outcome is fed back to the tracker. Established connections are never migrated by
    /// health state (ADR 0003/0008). Null (default) = no health management, behaviour
    /// unchanged from before VELO-15.
    /// </param>
    /// <param name="rttSampler">
    /// Reads each connection's TCP RTT for the statistics (VELO-102). Null (default) = the
    /// OS's TCP_INFO, which reports unknown where it is unavailable. Never affects NIC
    /// selection or the connection itself.
    /// </param>
    public ConnectionEngine(
        IReadOnlyList<NicBinding> bindings,
        EngineOptions? options = null,
        INicBoundConnector? connector = null,
        IReadOnlyDictionary<string, long>? linkSpeeds = null,
        NicHealthTracker? health = null,
        ITcpRttSampler? rttSampler = null)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Count == 0)
            throw new ArgumentException("At least one NIC binding is required.", nameof(bindings));
        _options = options ?? new EngineOptions();
        if (_options.MaxConnectAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConnectAttempts must be >= 1.");
        if (_options.ConnectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ConnectTimeout must be positive.");
        if (_options.OperationTimeout is { } opTimeout && opTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "OperationTimeout must be positive when set.");

        _bindings = bindings;
        _planner = new ConnectionPlanner(bindings, linkSpeeds);
        _adaptive = _options.Strategy == LoadBalancingStrategy.Adaptive
            ? new AdaptiveNicBalancer(bindings, _options.Adaptive, linkSpeeds)
            : null;
        _connector = connector ?? new NicBoundConnector();
        _health = health;
        _rttSampler = rttSampler ?? new TcpInfoRttSampler();
        _activeByBinding = new int[bindings.Count];
    }

    /// <summary>
    /// Opens a single connection, retrying up to <see cref="EngineOptions.MaxConnectAttempts"/>
    /// times; every retry prefers a NIC that has not been tried for this connection yet
    /// (once every NIC has been tried, attempts cycle — this covers single-NIC hosts and
    /// transient failures). Throws <see cref="ConnectionOpenFailedException"/> when all
    /// attempts failed and <see cref="OperationCanceledException"/> when cancelled; both
    /// cases are recorded in the engine statistics.
    /// </summary>
    public async Task<EngineConnection> OpenAsync(IPEndPoint remote, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ThrowIfDisposed();

        var tried = new List<NicBinding>();
        NicBinding first = SelectNicForAttempt(tried);
        var stats = NewStatistics(first, remote);
        Exception? lastError = null;

        try
        {
            for (int attempt = 1; attempt <= _options.MaxConnectAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                NicBinding binding = attempt == 1 ? first : SelectNicForAttempt(tried);
                tried.Add(binding);
                stats.ConnectAttempts = attempt;

                Stopwatch sw = Stopwatch.StartNew();
                try
                {
                    NicBoundConnection connection = await _connector
                        .ConnectAsync(binding, remote, _options.ConnectTimeout, cancellationToken)
                        .ConfigureAwait(false);
                    sw.Stop();

                    stats.EstablishedNicName = binding.NicName;
                    stats.ConnectLatency = sw.Elapsed;
                    stats.UnicastInterfaceApplied = connection.UnicastInterfaceApplied;
                    stats.Status = ConnectionStatus.Established;

                    int index = IndexOf(binding);
                    if (index >= 0) Interlocked.Increment(ref _activeByBinding[index]);
                    _adaptive?.RecordConnectResult(binding, success: true, sw.Elapsed);
                    _health?.RecordConnectSuccess(binding.NicName);

                    var engineConnection = new EngineConnection(connection, stats, _options, OnConnectionClosed, _rttSampler);
                    _openConnections[engineConnection] = 0;
                    return engineConnection;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw; // caller cancellation; classified by the outer handler
                }
                catch (OperationCanceledException)
                {
                    // The connector's per-attempt timeout fired (caller token untouched).
                    lastError = new TimeoutException($"connect timed out after {_options.ConnectTimeout}");
                    stats.LastError = lastError.Message;
                    _adaptive?.RecordConnectResult(binding, success: false, null);
                    _health?.RecordConnectFailure(binding.NicName);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    stats.LastError = $"{ex.GetType().Name}: {ex.Message}";
                    _adaptive?.RecordConnectResult(binding, success: false, null);
                    _health?.RecordConnectFailure(binding.NicName);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FinalizeStatistics(stats, ConnectionStatus.Cancelled, "cancelled by caller");
            throw;
        }

        FinalizeStatistics(stats, ConnectionStatus.Failed,
            lastError is null ? "no NIC binding available" : $"{lastError.GetType().Name}: {lastError.Message}");
        throw new ConnectionOpenFailedException(stats, lastError);
    }

    /// <summary>
    /// Opens <paramref name="count"/> connections concurrently. Connections whose open
    /// failed are recorded in the statistics and omitted from the result, so a partially
    /// failing run still yields its successful connections (inspect
    /// <see cref="Snapshot"/> for per-connection failure reasons). Cancellation
    /// propagates to the caller.
    /// </summary>
    public async Task<IReadOnlyList<EngineConnection>> OpenManyAsync(
        int count, IPEndPoint remote, CancellationToken cancellationToken = default)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        ArgumentNullException.ThrowIfNull(remote);
        ThrowIfDisposed();

        if (count == 0) return Array.Empty<EngineConnection>();

        var tasks = new Task<EngineConnection?>[count];
        for (int i = 0; i < count; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    return await OpenAsync(remote, cancellationToken).ConfigureAwait(false);
                }
                catch (ConnectionOpenFailedException)
                {
                    return null; // recorded in the engine statistics
                }
            }, cancellationToken);
        }

        EngineConnection?[] opened;
        try
        {
            opened = await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // A failed or cancelled batch must not leave sockets open: close every
            // connection established before the failure, then rethrow. (Task.WhenAll
            // only completes after all component tasks finished, so their results are
            // safe to inspect here.)
            foreach (Task<EngineConnection?> task in tasks)
                if (task.Status == TaskStatus.RanToCompletion && task.Result is { } established)
                    established.Close();
            throw;
        }

        var result = new List<EngineConnection>(count);
        foreach (EngineConnection? connection in opened)
            if (connection is not null) result.Add(connection);
        return result;
    }

    /// <summary>
    /// Captures an aggregate snapshot of every connection recorded by this engine
    /// (including in-flight and failed ones). Per-NIC rollups group by the NIC a
    /// connection was established on, falling back to its planned NIC, so a connection
    /// that failed on one NIC and established on another rolls up under the NIC that
    /// carried it. Open connections are asked for their current TCP RTT first; each
    /// connection contributes its latest RTT as one sample, so polling never inflates counts.
    /// </summary>
    public EngineStatistics Snapshot()
    {
        foreach (KeyValuePair<EngineConnection, byte> open in _openConnections)
            open.Key.RefreshTcpRtt();

        ConnectionStatistics[] all;
        lock (_statisticsLock) all = _statistics.ToArray();

        var nicBindings = new Dictionary<string, NicBinding>(StringComparer.Ordinal);
        foreach (NicBinding b in _bindings)
            if (!nicBindings.ContainsKey(b.NicName)) nicBindings[b.NicName] = b;

        var nicOrder = new List<string>();
        var perNic = new Dictionary<string, NicRollup>(StringComparer.Ordinal);
        var failures = new List<ConnectionFailureInfo>();
        var latenciesMs = new List<double>();
        var tcpRttsMs = new List<double>();

        int established = 0, closed = 0, failed = 0, cancelled = 0, pending = 0;
        long totalSent = 0, totalReceived = 0;

        foreach (ConnectionStatistics s in all)
        {
            string nic = s.EstablishedNicName ?? s.PlannedNicName;
            if (!perNic.TryGetValue(nic, out NicRollup? rollup))
            {
                rollup = new NicRollup { NicName = nic };
                perNic[nic] = rollup;
                nicOrder.Add(nic);
            }

            switch (s.Status)
            {
                case ConnectionStatus.Pending: pending++; break;
                case ConnectionStatus.Established: established++; rollup.Established++; break;
                case ConnectionStatus.Closed: closed++; rollup.Closed++; break;
                case ConnectionStatus.Failed: failed++; rollup.Failed++; break;
                case ConnectionStatus.Cancelled: cancelled++; rollup.Cancelled++; break;
            }

            long sent = s.BytesSent, received = s.BytesReceived;
            rollup.BytesSent += sent;
            rollup.BytesReceived += received;
            totalSent += sent;
            totalReceived += received;
            rollup.Attempts += s.ConnectAttempts;

            if (s.ConnectLatency is { } latency)
            {
                double ms = latency.TotalMilliseconds;
                rollup.LatenciesMs.Add(ms);
                latenciesMs.Add(ms);
            }

            if (s.TcpRtt is { } rtt)
            {
                rollup.TcpRttsMs.Add(rtt.TotalMilliseconds);
                tcpRttsMs.Add(rtt.TotalMilliseconds);
            }

            if (s.Status is ConnectionStatus.Failed or ConnectionStatus.Cancelled)
            {
                failures.Add(new ConnectionFailureInfo
                {
                    ConnectionId = s.Id,
                    NicName = nic,
                    Reason = s.FailureReason ?? s.LastError ?? "unknown",
                });
            }
        }

        var nicStats = new List<NicStatistics>(nicOrder.Count);
        foreach (string nic in nicOrder)
        {
            NicRollup r = perNic[nic];
            nicBindings.TryGetValue(nic, out NicBinding? binding);
            nicStats.Add(new NicStatistics
            {
                NicName = r.NicName,
                LocalAddress = binding?.LocalAddress.ToString() ?? string.Empty,
                InterfaceIndex = binding?.InterfaceIndex ?? 0,
                ConnectionsEstablished = r.Established,
                ConnectionsClosed = r.Closed,
                ConnectionsFailed = r.Failed,
                ConnectionsCancelled = r.Cancelled,
                ConnectAttempts = r.Attempts,
                BytesSent = r.BytesSent,
                BytesReceived = r.BytesReceived,
                AverageConnectLatency = Average(r.LatenciesMs),
                MaxConnectLatency = r.LatenciesMs.Count > 0 ? TimeSpan.FromMilliseconds(r.LatenciesMs.Max()) : null,
                ConnectLatencySamples = r.LatenciesMs.Count,
                AverageTcpRtt = Average(r.TcpRttsMs),
                TcpRttSamples = r.TcpRttsMs.Count,
            });
        }

        return new EngineStatistics
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Strategy = _options.Strategy.ToString(),
            PerNic = nicStats,
            TotalConnections = all.Length,
            Pending = pending,
            Established = established,
            Closed = closed,
            Failed = failed,
            Cancelled = cancelled,
            TotalBytesSent = totalSent,
            TotalBytesReceived = totalReceived,
            AverageConnectLatency = Average(latenciesMs),
            MaxConnectLatency = latenciesMs.Count > 0 ? TimeSpan.FromMilliseconds(latenciesMs.Max()) : null,
            ConnectLatencySamples = latenciesMs.Count,
            AverageTcpRtt = Average(tcpRttsMs),
            TcpRttSamples = tcpRttsMs.Count,
            Failures = failures,
        };
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        foreach (EngineConnection connection in _openConnections.Keys.ToList())
            connection.Close();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Picks the NIC for the next connect attempt of a connection being opened.
    /// LeastConnections uses live active-connection counts (dynamic); RoundRobin and
    /// Weighted consume deterministic <see cref="ConnectionPlanner"/> slots. Retries
    /// prefer NICs not in <paramref name="tried"/>; once every NIC has been tried the
    /// selection cycles back (the attempt budget still applies).
    ///
    /// With a health tracker (VELO-15) the candidate set is narrowed to the NICs the
    /// tracker reports as selectable, in priority order: selectable-and-untried first,
    /// then selectable (already tried — retrying a selectable NIC beats using an
    /// excluded one). When <b>every</b> NIC is excluded the unfiltered deterministic
    /// path below runs unchanged, so connections are never starved. Established
    /// connections are never touched by health state.
    /// </summary>
    private NicBinding SelectNicForAttempt(IReadOnlyCollection<NicBinding> tried)
    {
        if (_health is null)
            return SelectUnfiltered(tried);

        if (_adaptive is not null)
        {
            // Adaptive: express the exclusion through the balancer's tried mechanism —
            // ineligible NICs join tried, so the balancer prefers selectable-untried
            // NICs. If every NIC ends up excluded the balancer's own all-tried cycle
            // runs over the full set (deterministic fallback, no starvation).
            var effectiveTried = new List<NicBinding>(tried);
            foreach (NicBinding b in _bindings)
                if (!tried.Contains(b) && !_health.IsSelectable(b.NicName))
                    effectiveTried.Add(b);
            return _adaptive.Select(SnapshotActiveCounts(), effectiveTried);
        }

        List<NicBinding>? selectableUntried = null;
        List<NicBinding>? selectable = null;
        foreach (NicBinding b in _bindings)
        {
            if (!_health.IsSelectable(b.NicName)) continue;
            (selectable ??= new List<NicBinding>()).Add(b);
            if (!tried.Contains(b)) (selectableUntried ??= new List<NicBinding>()).Add(b);
        }

        if (selectableUntried is { Count: > 0 })
            return SelectWithin(selectableUntried);
        if (selectable is { Count: > 0 })
            return SelectWithin(selectable); // every selectable NIC was already tried for this connection
        return SelectUnfiltered(tried); // all NICs excluded: deterministic fallback (no starvation)
    }

    /// <summary>
    /// Strategy selection restricted to <paramref name="candidates"/> (all already
    /// filtered by health and, for the first pass, by tried). Deterministic; when the
    /// candidate set is the full untried set this matches the unfiltered path exactly.
    /// </summary>
    private NicBinding SelectWithin(List<NicBinding> candidates)
    {
        if (_options.Strategy == LoadBalancingStrategy.LeastConnections)
        {
            int best = -1;
            for (int i = 0; i < _bindings.Count; i++)
            {
                if (!candidates.Contains(_bindings[i])) continue;
                if (best < 0 || _activeByBinding[i] < _activeByBinding[best]) best = i;
            }
            return best >= 0 ? _bindings[best] : candidates[0];
        }

        // RoundRobin / WeightedByLinkSpeed consume deterministic planner slots; the
        // window logic and prefix-stability rules are the unfiltered path's.
        lock (_planLock)
        {
            EnsurePlan(_planCursor + _bindings.Count * 4 + 8);
            for (int i = _planCursor; i < _plan.Count; i++)
            {
                if (!candidates.Contains(_plan[i])) continue;
                _planCursor = i + 1;
                return _plan[i];
            }
        }

        foreach (NicBinding b in _bindings)
            if (candidates.Contains(b)) return b;
        return candidates[0];
    }

    /// <summary>
    /// The pre-VELO-15 selection, unchanged: LeastConnections by live active counts,
    /// RoundRobin/Weighted by planner slots, retries preferring untried NICs, cycling
    /// over everything once all were tried.
    /// </summary>
    private NicBinding SelectUnfiltered(IReadOnlyCollection<NicBinding> tried)
    {
        if (_adaptive is not null)
            return _adaptive.Select(SnapshotActiveCounts(), tried);

        if (_options.Strategy == LoadBalancingStrategy.LeastConnections)
        {
            int best = -1;
            for (int i = 0; i < _bindings.Count; i++)
            {
                if (tried.Contains(_bindings[i])) continue;
                if (best < 0 || _activeByBinding[i] < _activeByBinding[best]) best = i;
            }
            if (best >= 0) return _bindings[best];

            best = 0; // every NIC tried: cycle, preferring the least-loaded one
            for (int i = 1; i < _bindings.Count; i++)
                if (_activeByBinding[i] < _activeByBinding[best]) best = i;
            return _bindings[best];
        }

        lock (_planLock)
        {
            // Window large enough to contain every binding for RoundRobin and for any
            // sane weighted interleave; the fallback below covers pathological weights.
            EnsurePlan(_planCursor + _bindings.Count * 4 + 8);
            for (int i = _planCursor; i < _plan.Count; i++)
            {
                if (!tried.Contains(_plan[i]))
                {
                    _planCursor = i + 1;
                    return _plan[i];
                }
            }
        }

        foreach (NicBinding b in _bindings)
            if (!tried.Contains(b)) return b;
        return _bindings[0];
    }

    private void EnsurePlan(int size)
    {
        if (_plan.Count >= size) return;
        // ConnectionPlanner.Plan is prefix-stable for RoundRobin/Weighted, so regrowing
        // the plan keeps previously consumed slot assignments unchanged.
        _plan = _planner.Plan(size, _options.Strategy);
    }

    private ConnectionStatistics NewStatistics(NicBinding binding, IPEndPoint remote)
    {
        var stats = new ConnectionStatistics
        {
            Id = Interlocked.Increment(ref _nextConnectionId),
            PlannedNicName = binding.NicName,
            PlannedLocalAddress = binding.LocalAddress.ToString(),
            PlannedInterfaceIndex = binding.InterfaceIndex,
            RemoteEndPoint = remote.ToString(),
            StartedAtUtc = DateTimeOffset.UtcNow,
            Status = ConnectionStatus.Pending,
        };
        lock (_statisticsLock) _statistics.Add(stats);
        return stats;
    }

    private static void FinalizeStatistics(ConnectionStatistics stats, ConnectionStatus status, string reason)
    {
        stats.Status = status;
        stats.FailureReason = reason;
        stats.EndedAtUtc = DateTimeOffset.UtcNow;
    }

    private void OnConnectionClosed(EngineConnection connection)
    {
        _openConnections.TryRemove(connection, out _);
        int index = IndexOf(connection.Binding);
        if (index >= 0) Interlocked.Decrement(ref _activeByBinding[index]);
        FeedAdaptiveThroughput(connection);
    }

    /// <summary>
    /// Feeds the closed connection's achieved throughput (total application bytes over its
    /// lifetime) to the adaptive balancer. Derived purely from aggregate byte counters and
    /// timestamps — never from payload content. No-op for non-adaptive strategies.
    /// </summary>
    private void FeedAdaptiveThroughput(EngineConnection connection)
    {
        if (_adaptive is null) return;
        ConnectionStatistics s = connection.Statistics;
        if (s.EndedAtUtc is not { } ended) return;
        double seconds = (ended - s.StartedAtUtc).TotalSeconds;
        long bytes = s.BytesSent + s.BytesReceived;
        if (seconds > 0 && bytes > 0)
            _adaptive.RecordThroughput(connection.Binding, bytes / seconds);
    }

    private int[] SnapshotActiveCounts()
    {
        var snapshot = new int[_bindings.Count];
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i] = Volatile.Read(ref _activeByBinding[i]);
        return snapshot;
    }

    private int IndexOf(NicBinding binding)
    {
        for (int i = 0; i < _bindings.Count; i++)
            if (ReferenceEquals(_bindings[i], binding)) return i;
        return -1;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionEngine));
    }

    private static TimeSpan? Average(List<double> samplesMs) =>
        samplesMs.Count > 0 ? TimeSpan.FromMilliseconds(samplesMs.Average()) : null;

    private sealed class NicRollup
    {
        public required string NicName { get; init; }
        public int Established;
        public int Closed;
        public int Failed;
        public int Cancelled;
        public int Attempts;
        public long BytesSent;
        public long BytesReceived;
        public readonly List<double> LatenciesMs = new();
        public readonly List<double> TcpRttsMs = new();
    }
}
