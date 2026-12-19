using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Health;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Models;
using MultiLAN.Service.Engine;
using MultiLAN.Service.Ipc;
using MultiLAN.Service.Nics;
using MultiLAN.Service.Proxy;

namespace MultiLAN.Service;

/// <summary>
/// The Phase 4 service host: one piece of lifecycle logic shared by console execution
/// (development/testing) and Windows service execution (SCM) — <see cref="Program"/> only
/// differs in how it starts/stops this host.
///
/// Start: refresh the NIC inventory (Core detection/filtering — nothing re-implemented
/// here), create the engine session from the candidate bindings, start the IPC server.
/// Stop: stop accepting IPC connections, stop the refresh loop, dispose the engine.
/// The host never changes Windows network configuration (no routing, adapter, DNS or
/// firewall changes — and none are needed: Phase 4 is the host/IPC foundation; traffic
/// steering arrives with Phase 5).
///
/// NIC health (VELO-15): every successful refresh is also applied to a lifetime-spanning
/// <see cref="NicHealthMonitor"/> (link state, inventory diffs, address changes), and the
/// shared <see cref="MultiLAN.Core.Health.NicHealthTracker"/> is handed to the engine
/// session, which passes it to every engine it (re)builds. Unhealthy NICs are excluded
/// from <b>new</b> connection selection with cooldown + probe rejoin; established
/// connections are never migrated and the IPC <c>nics</c> response reports the per-NIC
/// state (docs/adr/0008).
///
/// Local proxy (VELO-31, docs/adr/0011): a <see cref="ProxyController"/> hosts the loopback-only
/// browser proxy on the engine session's engine. It is disabled after every start and is
/// enabled/disabled only through the consent-gated IPC write methods; engine rebuilds restart
/// it on the same port, and stop releases the port. The host still changes no Windows setting
/// (the system proxy is never touched — clients opt in by explicit configuration).
///
/// Robustness: a failing NIC refresh keeps the previous inventory (logged); a faulted IPC
/// accept loop is retried by <see cref="IpcServer"/> and reported via
/// <see cref="IpcServiceState.Error"/> when the retry budget is exhausted; stop and start
/// are cancellation-aware and idempotent where safe.
/// </summary>
public sealed class MultiLANServiceHost : IAsyncDisposable
{
    private readonly MultiLANServiceOptions _options;
    private readonly ILogger<MultiLANServiceHost> _logger;
    private readonly NicInventoryMonitor _monitor;
    private readonly NicHealthMonitor _healthMonitor;
    private readonly EngineSession _engineSession;
    private readonly ProxyController _proxy;
    private readonly IpcServer _ipcServer;
    private readonly Stopwatch _uptime = new();

    private volatile IpcServiceState _state = IpcServiceState.Stopped;
    private CancellationTokenSource? _refreshLoopCts;
    private Task? _refreshLoop;

    /// <param name="options">Host/IPC configuration; null = defaults. Validated here.</param>
    /// <param name="loggerFactory">Logging; null = no-op logger.</param>
    /// <param name="adapterSource">NIC enumeration seam; null = the live OS source. Tests inject synthetic sources.</param>
    /// <param name="adapterFilterOptions">NIC filter policy; null = Core defaults.</param>
    /// <param name="engineFactory">Engine creation seam; null = default <see cref="MultiLAN.Core.Engine.ConnectionEngine"/> factory. Tests inject scripted engines.</param>
    /// <param name="pipeFactory">IPC pipe creation seam; null = default (ACL-restricted on Windows). Tests inject pre-created/failing pipes.</param>
    /// <param name="acceptRetryDelay">Accept-loop retry delay seam; null = <see cref="MultiLANServiceOptions.AcceptLoopRetryDelay"/>.</param>
    /// <param name="timeProvider">Clock seam for the NIC health tracker (VELO-15); null = system time. Tests inject a manual clock to verify cooldowns deterministically.</param>
    /// <param name="proxyPolicyFactory">Local proxy destination-policy seam (VELO-31); null = production policy (built-in exclusions + Windows route check). Loopback tests disable the built-in exclusions.</param>
    public MultiLANServiceHost(
        MultiLANServiceOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        INetworkAdapterSource? adapterSource = null,
        AdapterFilterOptions? adapterFilterOptions = null,
        EngineSession.EngineFactory? engineFactory = null,
        Func<NamedPipeServerStream>? pipeFactory = null,
        Func<TimeSpan>? acceptRetryDelay = null,
        TimeProvider? timeProvider = null,
        ProxyController.PolicyFactory? proxyPolicyFactory = null)
    {
        _options = (options ?? new MultiLANServiceOptions()).Validate();
        ILoggerFactory factories = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = factories.CreateLogger<MultiLANServiceHost>();

        _monitor = new NicInventoryMonitor(
            adapterSource ?? new SystemNetworkAdapterSource(), adapterFilterOptions);

        // One health tracker for the host's whole lifetime: it survives engine-session
        // rebuilds (inventory changes) and is shared with every engine it creates, so
        // health state only shapes new-connection selection (docs/adr/0008).
        _healthMonitor = new NicHealthMonitor(_options.NicHealth, timeProvider);

        _engineSession = new EngineSession(_options.Engine,
            factories.CreateLogger<EngineSession>(), engineFactory, _healthMonitor.Tracker);

        _proxy = new ProxyController(_engineSession, factories.CreateLogger<ProxyController>(), proxyPolicyFactory);

        var processor = new IpcRequestProcessor(
            BuildStatus, BuildNicList, () => _engineSession.Snapshot(),
            factories.CreateLogger<IpcRequestProcessor>(), _proxy);
        _ipcServer = new IpcServer(_options, processor,
            factories.CreateLogger<IpcServer>(), pipeFactory, acceptRetryDelay);
        _ipcServer.FatalError += OnIpcFatalError;
    }

    /// <summary>Current lifecycle state.</summary>
    public IpcServiceState State => _state;

    /// <summary>Raised on every state transition.</summary>
    public event EventHandler<IpcServiceState>? StateChanged;

    /// <summary>The service-hosted local proxy (VELO-31). Disabled until enabled over IPC.</summary>
    public ProxyController Proxy => _proxy;

    /// <summary>The IPC pipe name in use (diagnostics/tests).</summary>
    public string PipeName => _options.PipeName;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_state is not (IpcServiceState.Stopped or IpcServiceState.Error))
            throw new InvalidOperationException($"Cannot start from state {_state}.");

        SetState(IpcServiceState.Starting);
        cancellationToken.ThrowIfCancellationRequested();
        _uptime.Restart();

        try
        {
            RefreshNow(); // first detection; also seeds the engine session
            StartRefreshLoop();

            await _ipcServer.StartAsync(cancellationToken);
            SetState(IpcServiceState.Running);

            _logger.LogInformation(
                "MultiLAN service host started (version {Version}, pipe '{PipeName}', {CandidateCount} candidate NIC(s), engine {EngineState})",
                ServiceVersion, PipeName, _monitor.GetCandidates().Count,
                _engineSession.HasEngine ? "active" : $"inactive ({_engineSession.Detail})");
        }
        catch
        {
            await StopCoreAsync(CancellationToken.None);
            SetState(IpcServiceState.Stopped);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_state is IpcServiceState.Stopped or IpcServiceState.Stopping)
            return; // idempotent

        IpcServiceState previous = _state;
        SetState(IpcServiceState.Stopping);
        await StopCoreAsync(cancellationToken, previous);
        SetState(IpcServiceState.Stopped);
        _uptime.Stop();
    }

    public ValueTask DisposeAsync() => new(StopAsync().ContinueWith(
        _ => GC.SuppressFinalize(this), TaskScheduler.Default));

    /// <summary>Builds the <c>status</c> payload from the current state (thread-safe).</summary>
    public IpcStatusResult BuildStatus()
    {
        // VELO-31: traffic distribution is active only while the local proxy listens — and
        // then only for clients explicitly configured to use it. Without the proxy the engine
        // session steers no traffic, so acceleration is not reported (ADR 0004 §11 / ADR 0011).
        IpcProxyStatusResult proxy = _proxy.GetStatus();
        bool active = proxy.State == IpcProxyState.Running;
        return new IpcStatusResult
        {
            State = _state,
            Version = ServiceVersion,
            UptimeSeconds = _uptime.IsRunning ? (long)_uptime.Elapsed.TotalSeconds : 0,
            AccelerationActive = active,
            CandidateNicCount = _monitor.GetCandidates().Count,
            Detail = active
                ? $"Local proxy listening on {proxy.ListenEndPoint}: only clients explicitly configured to use it are distributed across NICs (no Windows setting changed)."
                : _engineSession.Detail,
        };
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken, IpcServiceState? fromState = null)
    {
        _logger.LogInformation("MultiLAN service host stopping from state {State}", fromState ?? _state);

        // Order matters: stop accepting first, then the refresh loop, then the proxy (releases
        // its port and stops using the engine), then the engine.
        await _ipcServer.StopAsync(cancellationToken);
        StopRefreshLoop();
        await _proxy.StopAsync(CancellationToken.None);
        await _engineSession.DisposeAsync();

        _logger.LogInformation("MultiLAN service host stopped (no Windows network configuration was changed)");
    }

    // ---- NIC refresh -------------------------------------------------------------------

    private void StartRefreshLoop()
    {
        _refreshLoopCts = new CancellationTokenSource();
        CancellationToken token = _refreshLoopCts.Token;
        _refreshLoop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_options.NicRefreshInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    TryRefresh("periodic");
            }
            catch (OperationCanceledException)
            {
                // Expected on stop.
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "NIC refresh loop crashed unexpectedly");
            }
        }, token);
    }

    private void StopRefreshLoop()
    {
        _refreshLoopCts?.Cancel();
        try
        {
            _refreshLoop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The loop swallows its own exceptions; anything here is a stop-race artifact.
        }
        _refreshLoop = null;
        _refreshLoopCts?.Dispose();
        _refreshLoopCts = null;
    }

    /// <summary>Re-detects NICs now and rebuilds the engine session when the set changed.</summary>
    public void RefreshNow() => TryRefresh("manual");

    private void TryRefresh(string trigger)
    {
        try
        {
            NicInventoryMonitor.RefreshResult result = _monitor.Refresh();

            // Feed the health tracker on every successful refresh (even when the binding
            // set is unchanged — link state and address/identifier changes are applied
            // here). On detection failure below, no observations are applied and the
            // previous health state is kept: nothing is fabricated from a failed read.
            _healthMonitor.Observe(result);

            if (result.Changed)
            {
                // The proxy stops using the old engine before it is disposed and resumes on
                // the same port with the new one (VELO-31). Refresh runs on the start path or
                // the refresh-loop thread (no synchronization context), so blocking is safe.
                _proxy.RunEngineRebuildAsync(
                    () => _engineSession.Rebuild(result.Bindings.Bindings, result.Bindings.LinkSpeeds))
                    .GetAwaiter().GetResult();
                _logger.LogInformation(
                    "NIC inventory changed ({Trigger}): {CandidateCount} candidate(s), engine rebuilt",
                    trigger, result.Candidates.Count);
            }
            else
            {
                // Enabled-but-not-listening (WaitingForNics / Faulted) is retried every refresh.
                _proxy.EnsureRunningAsync().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            // Keep serving the previous inventory; detection failures are transient
            // (adapter enumeration can fail while a NIC is re-registering).
            _logger.LogError(ex, "NIC detection failed ({Trigger}); keeping the previous inventory", trigger);
        }
    }

    private void OnIpcFatalError()
    {
        if (_state == IpcServiceState.Running)
        {
            _logger.LogCritical("Transitioning to Error: the IPC server gave up");
            SetState(IpcServiceState.Error);
        }
    }

    private void SetState(IpcServiceState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(this, state);
    }

    private static string ServiceVersion =>
        typeof(MultiLANServiceHost).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    /// <summary>Builds the <c>nics</c> payload from the current inventory + health state (thread-safe).</summary>
    public IpcNicListResult BuildNicList()
    {
        var nics = new List<IpcNicInfo>(_monitor.GetAll().Count);
        foreach (AdapterInfo info in _monitor.GetAll())
        {
            // Health projection (VELO-15): tracked NICs report their state and reason;
            // untracked ones (excluded/virtual adapters) keep HealthState null.
            bool tracked = _healthMonitor.TryGetHealth(info.Name, out NicHealthRecord record);
            nics.Add(MapNic(info, tracked ? record : null));
        }
        return new IpcNicListResult { Nics = nics };
    }

    private static IpcNicInfo MapNic(AdapterInfo info, NicHealthRecord? health = null) => new()
    {
        Name = info.Name,
        Description = info.Description,
        IsCandidate = info.IsCandidate,
        ExclusionReason = info.ExclusionReason,
        IsVirtual = info.IsVirtual,
        LinkSpeedBitsPerSecond = info.Descriptor.SpeedBitsPerSecond,
        Address = FirstRoutableAddress(info),
        InterfaceIndex = info.Descriptor.IPv4InterfaceIndex,
        HealthState = health?.State,
        HealthReason = health?.Reason ?? string.Empty,
    };

    private static string FirstRoutableAddress(AdapterInfo info)
    {
        foreach (IpAddressInfo address in info.Descriptor.UnicastAddresses)
        {
            if (address.Address.IsIPv6LinkLocal) continue;
            string text = address.Address.ToString();
            if (address.IsIPv4 && text.StartsWith("169.254.", StringComparison.Ordinal)) continue;
            return text;
        }
        return string.Empty;
    }
}
