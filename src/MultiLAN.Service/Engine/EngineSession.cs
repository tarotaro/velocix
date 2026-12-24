using Microsoft.Extensions.Logging;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Health;
using MultiLAN.Core.Net;

namespace MultiLAN.Service.Engine;

/// <summary>
/// Owns the service's <see cref="ConnectionEngine"/> lifecycle: the engine is (re)created
/// from the current candidate binding set and disposed when that set changes or the host
/// stops. Phase 4 creates the engine but steers no traffic yet (traffic distribution
/// arrives with the Phase 5 proxy/WFP work) — the session exists so the statistics surface,
/// the lifecycle integration and the Phase 5 plug-in point are real and tested now.
///
/// Statistics survive engine rebuilds (VELO-60, docs/adr/0015): every disposed engine's
/// cumulative snapshot is captured exactly once into an <see cref="EngineStatisticsAccumulator"/>
/// and merged into every later <see cref="Snapshot"/> — bytes, attempts, terminal counts,
/// latency samples and (capped, id-remapped) failure details carry across generations,
/// while the live gauges (established/pending) honestly describe the current engine only
/// (a rebuild disposes the old engine's connections). Each engine instance is captured
/// once and never while a <see cref="Snapshot"/> is being taken, so nothing is
/// double-counted; <see cref="Snapshot"/> merging is pure.
/// </summary>
public sealed class EngineSession : IAsyncDisposable
{
    /// <summary>
    /// Creates the engine for a binding set. Tests/embedders inject scripted engines
    /// (e.g. with a scripted <c>INicBoundConnector</c>); null uses the default factory.
    /// </summary>
    public delegate ConnectionEngine EngineFactory(
        IReadOnlyList<NicBinding> bindings,
        IReadOnlyDictionary<string, long> linkSpeeds,
        EngineOptions options);

    private readonly EngineOptions _options;
    private readonly EngineFactory _factory;
    private readonly ILogger<EngineSession> _logger;
    private readonly NicHealthTracker? _health;
    private readonly object _lock = new();

    private ConnectionEngine? _engine;
    private IReadOnlyList<NicBinding> _bindings = Array.Empty<NicBinding>();
    private string? _detail;
    private int _createdCount;

    // VELO-60: cumulative statistics of every disposed engine generation (lifetime of the
    // session). Captured once per engine in DisposeEngineLocked; merged in Snapshot().
    private readonly EngineStatisticsAccumulator _statisticsHistory = new();

    /// <param name="health">
    /// Shared NIC health tracker (VELO-15). The host creates one tracker and passes the
    /// same instance to every engine it (re)builds, so health state survives rebuilds and
    /// only shapes new-connection selection. Null (default) = no health management; the
    /// session behaves exactly as before VELO-15. Injected <paramref name="factory"/>s
    /// that want health management close over the tracker themselves.
    /// </param>
    public EngineSession(
        EngineOptions? options,
        ILogger<EngineSession> logger,
        EngineFactory? factory = null,
        NicHealthTracker? health = null)
    {
        _options = options ?? new EngineOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _health = health;
        _factory = factory ?? DefaultFactory;
    }

    /// <summary>True when an engine instance currently exists.</summary>
    public bool HasEngine
    {
        get { lock (_lock) return _engine is not null; }
    }

    /// <summary>How many engines have been created so far (increments on every rebuild).</summary>
    public int CreatedEngineCount
    {
        get { lock (_lock) return _createdCount; }
    }

    /// <summary>
    /// The current engine and the bindings it was built from (VELO-31: the service-hosted
    /// local proxy opens its accelerated connections through this engine, so proxy traffic
    /// shows up in the same per-NIC statistics as everything else). Null engine = none.
    /// The engine is owned by the session: callers must not dispose it, and must stop using
    /// it before the next <see cref="Rebuild"/> (the host serialises this via
    /// <c>ProxyController.RunEngineRebuildAsync</c>).
    /// </summary>
    public (ConnectionEngine? Engine, IReadOnlyList<NicBinding> Bindings) Current
    {
        get { lock (_lock) return (_engine, _bindings); }
    }

    /// <summary>Human-readable reason why no engine exists (null when one does).</summary>
    public string? Detail
    {
        get { lock (_lock) return _detail; }
    }

    /// <summary>
    /// Disposes the current engine (if any) and creates a fresh one for
    /// <paramref name="bindings"/>. An empty binding set leaves the session without an
    /// engine (reported via <see cref="Detail"/>); a factory failure is logged and leaves
    /// the session without an engine rather than crashing the host.
    /// </summary>
    public void Rebuild(IReadOnlyList<NicBinding> bindings, IReadOnlyDictionary<string, long> linkSpeeds)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(linkSpeeds);

        lock (_lock)
        {
            DisposeEngineLocked();

            if (bindings.Count == 0)
            {
                _detail = "no candidate NICs with a usable IPv4 address; engine session inactive";
                _logger.LogWarning("Engine session inactive: {Detail}", _detail);
                return;
            }

            try
            {
                _engine = _factory(bindings, linkSpeeds, _options);
                _bindings = bindings.ToList();
                _detail = null;
                _createdCount++;
                _logger.LogInformation("Engine session created with {BindingCount} NIC binding(s)", bindings.Count);
            }
            catch (Exception ex)
            {
                _engine = null;
                _detail = $"engine creation failed: {ex.Message}";
                _logger.LogError(ex, "Engine session creation failed; statistics will be empty");
            }
        }
    }

    /// <summary>
    /// The current aggregate statistics: the engine's live snapshot merged with the
    /// cumulative history of the engine generations this session has disposed (VELO-60),
    /// or a zero-filled snapshot when no engine session exists and nothing was recorded
    /// yet (honest "no data", never fabricated numbers). Live gauges (established/pending)
    /// describe the current engine only; cumulative counters span every generation.
    /// </summary>
    public EngineStatistics Snapshot()
    {
        // VELO-100: reading the engine and merging the history is one atomic step. A rebuild
        // in between would move this engine into the history and count it twice. Lock order
        // (session, then engine/accumulator) is the same as in DisposeEngineLocked.
        lock (_lock)
        {
            EngineStatistics current = _engine?.Snapshot() ?? EmptyStatistics();
            return _statisticsHistory.HasHistory ? _statisticsHistory.Merge(current) : current;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lock) DisposeEngineLocked();
        return ValueTask.CompletedTask;
    }

    private void DisposeEngineLocked()
    {
        if (_engine is null) return;
        ConnectionEngine engine = _engine;
        _engine = null;
        _bindings = Array.Empty<NicBinding>();
        // ConnectionEngine.DisposeAsync completes synchronously (it closes recorded
        // sockets inline), so awaiting it here never blocks; the call is still made
        // through the async API to stay correct if that ever changes.
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // VELO-60: capture this engine's cumulative statistics exactly once — after its
        // dispose, so connections that were open at rebuild time are already recorded
        // as closed and the carried snapshot reflects their final accounting. The engine
        // reference is cleared above before any exception path could reach this point
        // twice, so no generation is ever captured (and counted) twice.
        _statisticsHistory.Capture(engine.Snapshot());

        _logger.LogInformation("Engine session disposed");
    }

    private EngineStatistics EmptyStatistics() => new()
    {
        GeneratedAtUtc = DateTimeOffset.UtcNow,
        Strategy = _options.Strategy.ToString(),
        PerNic = Array.Empty<NicStatistics>(),
        TotalConnections = 0,
        Pending = 0,
        Established = 0,
        Closed = 0,
        Failed = 0,
        Cancelled = 0,
        TotalBytesSent = 0,
        TotalBytesReceived = 0,
        AverageConnectLatency = null,
        MaxConnectLatency = null,
        Failures = Array.Empty<ConnectionFailureInfo>(),
    };

    private ConnectionEngine DefaultFactory(
        IReadOnlyList<NicBinding> bindings,
        IReadOnlyDictionary<string, long> linkSpeeds,
        EngineOptions options)
        => new(bindings, options, linkSpeeds: linkSpeeds, health: _health);
}
