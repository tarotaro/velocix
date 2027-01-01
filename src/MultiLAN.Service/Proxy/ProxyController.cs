using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Service.Engine;

namespace MultiLAN.Service.Proxy;

/// <summary>Proxy control surface used by the IPC request processor (VELO-31).</summary>
public interface IProxyControl
{
    /// <summary>Current state and counters (thread-safe, never throws).</summary>
    IpcProxyStatusResult GetStatus();

    /// <summary>
    /// Enables the loopback proxy on <paramref name="port"/>. Throws
    /// <see cref="ProxyControlException"/> when the listener cannot be opened (nothing stays
    /// enabled in that case). With no engine (no candidate NIC) the proxy is enabled in
    /// <see cref="IpcProxyState.WaitingForNics"/> and starts listening once NICs return.
    /// </summary>
    Task<IpcProxyStatusResult> StartAsync(int port, CancellationToken cancellationToken = default);

    /// <summary>Disables the proxy and releases its port (idempotent).</summary>
    Task<IpcProxyStatusResult> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>A proxy control operation was valid but could not be carried out (reported as <see cref="IpcErrorCode.OperationFailed"/>).</summary>
public sealed class ProxyControlException : Exception
{
    public ProxyControlException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Hosts the VELO-29 <see cref="LocalProxyServer"/> inside the Windows service (VELO-31,
/// docs/adr/0011). The proxy opens its accelerated connections through the
/// <see cref="EngineSession"/>'s current engine, so proxy traffic appears in the same per-NIC
/// engine statistics the dashboard already shows.
///
/// Lifecycle rules:
/// <list type="bullet">
///   <item>Disabled by default after every service start — enablement is an explicit, per-run
///   user action over IPC and is never persisted (no silent auto-start).</item>
///   <item>Engine rebuilds (NIC set changed) stop the listener before the old engine is disposed
///   and restart it on the same port with the new engine
///   (<see cref="RunEngineRebuildAsync"/>). Established proxied connections are closed by the
///   rebuild (the old engine closes its sockets) — clients reconnect, as with any proxy restart.</item>
///   <item>No candidate NIC → <see cref="IpcProxyState.WaitingForNics"/> (port closed, i.e.
///   configured clients fail fast rather than being silently routed); a failed restart →
///   <see cref="IpcProxyState.Faulted"/>. Both are retried by <see cref="EnsureRunningAsync"/>
///   on every NIC refresh.</item>
///   <item>Stop / service stop disposes the listener so the port is released immediately.</item>
/// </list>
///
/// Invariants (unchanged from ADR 0010): loopback-only listen (enforced by
/// <see cref="LocalProxyOptions.Create"/>), and no change to the Windows system proxy, routes,
/// DNS or adapter settings — clients use the proxy only when explicitly configured to.
/// </summary>
public sealed class ProxyController : IProxyControl, IAsyncDisposable
{
    /// <summary>Builds the destination policy for a listener; <paramref name="bindings"/> are the engine's bindings.</summary>
    public delegate DestinationPolicy PolicyFactory(IPEndPoint listenEndPoint, IReadOnlyList<NicBinding> bindings);

    private static readonly int[] RestartBackoffMs = { 0, 250, 1000 };

    private readonly EngineSession _session;
    private readonly ILogger _logger;
    private readonly PolicyFactory _policyFactory;
    private readonly Func<int, LocalProxyOptions> _optionsFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();

    // Guarded by _sync for reads from GetStatus; mutated only while holding _gate.
    private bool _enabled;
    private int _port;
    private LocalProxyServer? _server;
    private IpcProxyState _state = IpcProxyState.Disabled;
    private string? _detail;

    /// <param name="session">Engine provider (not owned).</param>
    /// <param name="logger">Audit/diagnostic log. Never receives payload, headers or credentials.</param>
    /// <param name="policyFactory">Destination policy seam; null = production policy (built-in exclusions + Windows route check).</param>
    /// <param name="optionsFactory">Listener options seam; null = loopback options for the given port.</param>
    public ProxyController(
        EngineSession session,
        ILogger logger,
        PolicyFactory? policyFactory = null,
        Func<int, LocalProxyOptions>? optionsFactory = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _policyFactory = policyFactory ?? DefaultPolicy;
        _optionsFactory = optionsFactory ?? DefaultOptions;
    }

    /// <summary>True while the listener is open.</summary>
    public bool IsRunning
    {
        get { lock (_sync) return _state == IpcProxyState.Running; }
    }

    public IpcProxyStatusResult GetStatus()
    {
        LocalProxyServer? server;
        IpcProxyState state;
        bool enabled;
        int port;
        string? detail;
        lock (_sync)
        {
            server = _server;
            state = _state;
            enabled = _enabled;
            port = _port;
            detail = _detail;
        }

        LocalProxyStatistics? s = server?.Snapshot();
        return new IpcProxyStatusResult
        {
            State = state,
            Enabled = enabled,
            Port = port,
            ListenEndPoint = state == IpcProxyState.Running ? server?.ListenEndPoint.ToString() : null,
            Detail = detail,
            SystemProxyModified = false,
            Accepted = s?.Accepted ?? 0,
            Active = s?.Active ?? 0,
            Accelerated = s?.Accelerated ?? 0,
            Direct = s?.Direct ?? 0,
            FallbackToDirect = s?.FallbackToDirect ?? 0,
            Rejected = s?.Rejected ?? 0,
            Failed = s?.Failed ?? 0,
            DirectBytesUp = s?.DirectBytesUp ?? 0,
            DirectBytesDown = s?.DirectBytesDown ?? 0,
            PerNic = s is null
                ? Array.Empty<IpcProxyNicInfo>()
                : s.PerNic.Select(n => new IpcProxyNicInfo
                {
                    NicName = n.NicName,
                    Connections = n.Connections,
                    Active = n.Active,
                    BytesUp = n.BytesUp,
                    BytesDown = n.BytesDown,
                }).ToList(),
        };
    }

    public async Task<IpcProxyStatusResult> StartAsync(int port, CancellationToken cancellationToken = default)
    {
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_enabled && port == _port && _state is IpcProxyState.Running or IpcProxyState.WaitingForNics)
                return GetStatus(); // idempotent re-enable

            await StopServerAsync().ConfigureAwait(false);
            SetFields(enabled: false, port: port, IpcProxyState.Disabled, null);

            try
            {
                StartServer(port);
            }
            catch (Exception ex)
            {
                string reason = $"cannot listen on loopback port {port}: {ex.Message}";
                SetFields(enabled: false, port: port, IpcProxyState.Disabled, $"Last enable attempt failed: {reason}");
                _logger.LogWarning(ex, "Local proxy enable failed ({Reason}); proxy stays disabled", reason);
                throw new ProxyControlException(reason, ex);
            }

            lock (_sync) _enabled = true;
            LogState("enabled");
            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IpcProxyStatusResult> StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool wasEnabled;
            lock (_sync) wasEnabled = _enabled;
            await StopServerAsync().ConfigureAwait(false);
            int port;
            lock (_sync) port = _port;
            SetFields(enabled: false, port: port, IpcProxyState.Disabled, null);
            if (wasEnabled)
                _logger.LogInformation("Local proxy disabled; loopback port {Port} released (no Windows setting was changed)", port);
            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs an engine rebuild with the listener stopped: the proxy stops using the old engine
    /// before <paramref name="rebuild"/> disposes it, then restarts on the same port with the
    /// new engine when the proxy is enabled.
    /// </summary>
    public async Task RunEngineRebuildAsync(Action rebuild)
    {
        ArgumentNullException.ThrowIfNull(rebuild);
        await RunConditionalEngineRebuildAsync(() => rebuild).ConfigureAwait(false);
    }

    // Decide under the gate whether the engine must be replaced. In-place updates
    // keep the listener and its established proxy connections alive.
    internal async Task RunConditionalEngineRebuildAsync(Func<Action?> prepare)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Action? rebuild = prepare();
            if (rebuild is null)
            {
                await RetryIfNeededAsync().ConfigureAwait(false);
                return;
            }

            bool enabled;
            lock (_sync) enabled = _enabled;
            if (enabled)
            {
                await StopServerAsync().ConfigureAwait(false);
                lock (_sync) _state = IpcProxyState.Faulted; // transient; replaced below
            }

            rebuild();

            if (enabled)
                await TryRestartAsync("engine rebuilt").ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Retries opening the listener when enabled but not running (WaitingForNics / Faulted).</summary>
    public async Task EnsureRunningAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RetryIfNeededAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    // ---- internals (caller holds _gate) ---------------------------------------------------

    private Task RetryIfNeededAsync()
    {
        bool retry;
        lock (_sync) retry = _enabled && _server is null;
        return retry ? TryRestartAsync("periodic retry") : Task.CompletedTask;
    }

    private async Task TryRestartAsync(string trigger)
    {
        int port;
        lock (_sync) port = _port;
        Exception? last = null;
        foreach (int delay in RestartBackoffMs)
        {
            if (delay > 0) await Task.Delay(delay).ConfigureAwait(false);
            try
            {
                StartServer(port);
                LogState($"resumed ({trigger})");
                return;
            }
            catch (SocketException ex)
            {
                // The just-closed port can be briefly unavailable (e.g. TIME_WAIT with an
                // exclusive bind on Windows); retry a few times before reporting Faulted.
                last = ex;
            }
            catch (Exception ex)
            {
                last = ex;
                break;
            }
        }

        string reason = $"cannot reopen loopback port {port} ({trigger}): {last?.Message}";
        SetFields(enabled: true, port: port, IpcProxyState.Faulted, reason + " — retried on the next NIC refresh");
        _logger.LogError(last, "Local proxy restart failed: {Reason}", reason);
    }

    /// <summary>Opens the listener on the current engine, or enters WaitingForNics when there is none.</summary>
    private void StartServer(int port)
    {
        (ConnectionEngine? engine, IReadOnlyList<NicBinding> bindings) = _session.Current;
        if (engine is null)
        {
            SetFields(enabled: true, port: port, IpcProxyState.WaitingForNics,
                $"Waiting for a candidate NIC ({_session.Detail ?? "no engine"}); the loopback port is not listening.");
            return;
        }

        LocalProxyOptions options = _optionsFactory(port);
        var server = new LocalProxyServer(options, engine, listen => _policyFactory(listen, bindings));
        server.ConnectionCompleted += r =>
        {
            // No destination here: the service log must not become a browsing history.
            if (r.Error == LocalProxyServer.IdleTimeoutError)
                _logger.LogDebug("Proxy connection #{Id} closed: {Reason} (limit {IdleTimeout}, up {BytesUp}, down {BytesDown})",
                    r.Id, r.Error, options.IdleTimeout, r.BytesUp, r.BytesDown);
        };
        try
        {
            server.Start();
        }
        catch
        {
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        lock (_sync)
        {
            _server = server;
            // A configured port of 0 (tests) is pinned to the bound port so restarts reuse it.
            if (_port == 0 || port == 0) _port = server.ListenEndPoint.Port;
            _state = IpcProxyState.Running;
            _detail = null;
        }
    }

    private async Task StopServerAsync()
    {
        LocalProxyServer? server;
        lock (_sync)
        {
            server = _server;
            _server = null;
        }
        if (server is not null)
            await server.DisposeAsync().ConfigureAwait(false);
    }

    private void SetFields(bool enabled, int port, IpcProxyState state, string? detail)
    {
        lock (_sync)
        {
            _enabled = enabled;
            _port = port;
            _state = state;
            _detail = detail;
        }
    }

    private void LogState(string action)
    {
        IpcProxyStatusResult s = GetStatus();
        if (s.State == IpcProxyState.Running)
            _logger.LogInformation(
                "Local proxy {Action}: listening on {EndPoint} (loopback only; no Windows proxy/route/DNS/adapter setting changed)",
                action, s.ListenEndPoint);
        else
            _logger.LogWarning("Local proxy {Action} but not listening: {State} ({Detail})", action, s.State, s.Detail);
    }

    private static LocalProxyOptions DefaultOptions(int port) => LocalProxyOptions.Create(
        new IPEndPoint(IPAddress.Loopback, port),
        idleTimeout: TimeSpan.FromMinutes(5));

    private static DestinationPolicy DefaultPolicy(IPEndPoint listen, IReadOnlyList<NicBinding> bindings) =>
        new(new DestinationPolicyOptions
        {
            Bindings = bindings,
            ProxyListenEndPoint = listen,
            UseBuiltInExclusions = true,
            RouteInspector = new WindowsRouteInspector(),
        });
}
