using System.Diagnostics;
using System.Text.Json;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services.Ipc;

/// <summary>
/// The real <see cref="IServiceConnection"/>: talks to the Phase 4 Windows service over the
/// local IPC pipe and turns its answers into <see cref="ServiceSnapshot"/>s, so the
/// dashboard binds to live service state without any view-model changes (the Phase 3
/// abstraction anticipated exactly this implementation).
///
/// GUI error contract (docs/adr/0004-service-host-and-ipc.md) — every failure becomes an
/// explicit snapshot state, never a crash and never fabricated data:
/// <list type="bullet">
/// <item><b>Service not running / unreachable</b> (connect refused, timeout, broken pipe)
/// → <see cref="ServiceAvailability.Unavailable"/> with the reason in <c>Detail</c>.</item>
/// <item><b>Insufficient permissions</b> (pipe ACL denied — the OS surfaces
/// <see cref="UnauthorizedAccessException"/>) → <see cref="ServiceAvailability.Error"/>.</item>
/// <item><b>Invalid/unknown request, protocol mismatch, server error</b> (error responses
/// from the service) → <see cref="ServiceAvailability.Error"/> with the error code.</item>
/// </list>
///
/// <see cref="ConnectAsync"/> and <see cref="RefreshAsync"/> never throw for service-side
/// problems (only caller cancellation propagates as <see cref="OperationCanceledException"/>),
/// which is what makes the background polling loop safe. Statistics come from the service's
/// real <see cref="EngineStatistics"/> — this class never computes or invents transfer
/// numbers (rates are derived from them by <see cref="Throughput.ThroughputSampler"/>).
/// </summary>
public sealed class IpcServiceConnection : IServiceConnection, IProxyControlConnection, INicSelectionConnection, IAppRulesConnection,
    IEngineStrategyConnection, IAsyncDisposable
{
    private readonly IpcServiceConnectionOptions _options;
    private readonly IIpcTransport _transport;

    // Released to end the current wait early when the interval changes.
    private readonly SemaphoreSlim _pollIntervalChanged = new(0, 1);
    private long _pollIntervalTicks;

    private volatile ServiceSnapshot _current;
    private volatile IReadOnlyList<IpcNicInfo>? _serviceNicList;
    private volatile IpcAppRulesResult? _appRules; // last fetched; valid while the status reports its revision
    private volatile ServiceRun? _strategyRun; // the service run last asked for engine.strategy, and whether it knows it
    private readonly SemaphoreSlim _strategyProbe = new(1, 1); // held while a run is asked for the first time

    // VELO-291 review round 4 (P2): observation publish guard. Every observation (connect or
    // refresh) stamps itself with a monotonically increasing sequence when it STARTS; a push only
    // replaces the published state when its observation is not older than the newest one already
    // published. A slow observation — e.g. a polling refresh whose status read said "Running" but
    // whose later IPC reads stalled on a busy pipe — that completes AFTER a proxy stop published
    // Disabled must not republish its stale Running snapshot over it: the apply-time live re-check
    // would otherwise see a state that no longer exists and point WinINET at the stopped listener.
    private readonly object _publishLock = new();
    private long _observationSequence; // incremented (Interlocked) at the start of every observation
    private long _publishedSequence;   // sequence of the newest observation already published (under _publishLock)

    private int _requestId;
    private CancellationTokenSource? _pollCts;
    private Task? _pollLoop;
    private volatile bool _disposed;

    public IpcServiceConnection(IpcServiceConnectionOptions? options = null, IIpcTransport? transport = null)
    {
        _options = options ?? new IpcServiceConnectionOptions();
        _transport = transport ?? new NamedPipeIpcTransport(_options);
        _pollIntervalTicks = _options.PollInterval.Ticks;
        _current = ServiceSnapshot.Unavailable();
    }

    /// <summary>The most recent snapshot (never null; defaults to Unavailable).</summary>
    public ServiceSnapshot Current => _current;

    /// <summary>Raised whenever <see cref="Current"/> is replaced.</summary>
    public event EventHandler<ServiceSnapshot>? SnapshotChanged;

    /// <summary>
    /// NIC inventory as reported by the service on the last successfully published observation
    /// (null until then); it updates atomically with the snapshot it belongs to (round-4 guard),
    /// never from a stale observation. The dashboard's primary NIC list stays the local Core
    /// inventory; this is the service-side view for cross-checking/diagnostics.
    /// </summary>
    public IReadOnlyList<IpcNicInfo>? ServiceNicList => _serviceNicList;

    /// <summary>
    /// Initial connection: pushes <see cref="ServiceAvailability.Connecting"/>, then fetches
    /// status + NIC list + statistics and pushes the resulting Connected snapshot — or maps
    /// the failure onto Unavailable/Error per the contract above. Only caller cancellation
    /// propagates (as <see cref="OperationCanceledException"/>).
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(IpcServiceConnection));

        long observation = Interlocked.Increment(ref _observationSequence);

        Push(observation, new ServiceSnapshot
        {
            Availability = ServiceAvailability.Connecting,
            Detail = "Connecting to the MultiLAN service...",
        });

        try
        {
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);
            ServiceRun run = ServiceRun.Of(status);
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);
            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);
            IpcAppRulesResult? appRules = await GetAppRulesAsync(status, cancellationToken).ConfigureAwait(false);
            (IpcEngineStrategyResult? strategy, string? strategyError) = await TryGetEngineStrategyAsync(run, cancellationToken).ConfigureAwait(false);

            Push(observation, Connected(status, statistics, proxy, proxySupported, nics, appRules, strategy, strategyError), nics.Nics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // caller cancelled; leave the current snapshot untouched
        }
        catch (Exception ex)
        {
            Push(observation, MapFailure(ex));
        }
    }

    /// <summary>
    /// Re-fetches status + statistics (and the NIC list when not yet loaded) and pushes the
    /// result. Used by the polling loop and by manual refresh. Same never-throw contract as
    /// <see cref="ConnectAsync"/>.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        long observation = Interlocked.Increment(ref _observationSequence);

        try
        {
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);
            ServiceRun run = ServiceRun.Of(status);

            // VELO-56: re-fetch the NIC list on every refresh (it is a cheap local read on
            // the service), so per-NIC health — link down, cooldown, rejoin — and the current
            // NIC selection reach the dashboard without a reconnect. The list is published
            // together with the snapshot (round 4 guard), never before it.
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);

            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);
            IpcAppRulesResult? appRules = await GetAppRulesAsync(status, cancellationToken).ConfigureAwait(false);
            (IpcEngineStrategyResult? strategy, string? strategyError) = await TryGetEngineStrategyAsync(run, cancellationToken).ConfigureAwait(false);

            Push(observation, Connected(status, statistics, proxy, proxySupported, nics, appRules, strategy, strategyError), nics.Nics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Polling cancelled (stop/dispose): expected, nothing to push.
        }
        catch (Exception ex)
        {
            Push(observation, MapFailure(ex));
        }
    }

    /// <summary>
    /// Interval of the background refresh loop. A change takes effect immediately: a running
    /// loop refreshes once and then continues at the new interval.
    /// </summary>
    public TimeSpan PollInterval
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _pollIntervalTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            if (Interlocked.Exchange(ref _pollIntervalTicks, value.Ticks) == value.Ticks) return;
            try { _pollIntervalChanged.Release(); }
            catch (SemaphoreFullException) { } // a wake-up is already pending
        }
    }

    /// <summary>
    /// Starts the background refresh loop (idempotent). Each tick calls
    /// <see cref="RefreshAsync"/>, so a service that starts later is picked up automatically
    /// and a service that stops moves the dashboard to Unavailable/Error explicitly.
    /// </summary>
    public void StartPolling(TimeSpan? interval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(IpcServiceConnection));

        lock (this)
        {
            if (_pollCts is not null) return; // already polling

            if (interval is { } requested) PollInterval = requested;
            CancellationTokenSource cts = new();
            _pollCts = cts;

            // Capture the token ONCE: StopPollingAsync disposes the CTS as soon as it
            // cancels it, and touching the (disposed) source afterwards — e.g.
            // cts.Token or cts.IsCancellationRequested from another thread — would throw
            // ObjectDisposedException. A captured CancellationToken stays safe to read
            // and pass along after its source is disposed.
            CancellationToken token = cts.Token;
            _pollLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await _pollIntervalChanged.WaitAsync(PollInterval, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    try
                    {
                        await RefreshAsync(token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // RefreshAsync maps every service-side failure onto a snapshot and
                        // only propagates caller cancellation, which breaks the loop above.
                        // This catch is defense-in-depth for the polling loop only.
                    }
                }
            });
        }
    }

    /// <summary>Stops the background refresh loop (idempotent).</summary>
    public Task StopPollingAsync()
    {
        Task loop;
        lock (this)
        {
            _pollCts?.Cancel();
            loop = _pollLoop!;
            _pollLoop = null;
            _pollCts?.Dispose();
            _pollCts = null;
        }
        return loop ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopPollingAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    // ---- proxy control (VELO-31) ----------------------------------------------------------

    /// <summary>
    /// Asks the service to enable the loopback proxy. Sends <c>userConsent: true</c>, so call
    /// this only after the user explicitly confirmed. Never throws for service-side problems;
    /// on success a fresh snapshot is pushed.
    /// </summary>
    public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        => ProxyCommandAsync(IpcMethods.ProxyStart, new IpcProxyStartParams { Port = port, UserConsent = true }, cancellationToken);

    /// <summary>Asks the service to disable the proxy (idempotent). Same contract as <see cref="StartProxyAsync"/>.</summary>
    public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
        => ProxyCommandAsync(IpcMethods.ProxyStop, null, cancellationToken);

    private async Task<ProxyCommandResult> ProxyCommandAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        if (_disposed) return ProxyCommandResult.Fail("The service connection is closed.");

        ProxyCommandResult result;
        try
        {
            IpcProxyStatusResult status = await RequestAsync<IpcProxyStatusResult>(method, cancellationToken, parameters).ConfigureAwait(false);
            result = ProxyCommandResult.Ok(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = ProxyCommandResult.Fail(ex.Code == IpcErrorCode.UnknownMethod
                ? "This service version does not support proxy control."
                : $"{ex.Code}: {ex.Message}", ex.Code);
        }
        catch (UnauthorizedAccessException)
        {
            result = ProxyCommandResult.Fail("Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = ProxyCommandResult.Fail($"Service unreachable: {ex.Message}");
        }

        // Reflect the new state (or the failure) in the dashboard right away.
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // ---- NIC selection (VELO-56) ----------------------------------------------------------------

    /// <summary>
    /// Asks the service to select the given candidate NICs (empty = automatic). Sends
    /// <c>userConsent: true</c>, so call this only after the user explicitly applied a
    /// selection. Never throws for service-side problems; on success a fresh snapshot (with
    /// the new selection) is pushed.
    /// </summary>
    public Task<NicSelectionCommandResult> SelectNicsAsync(IReadOnlyList<string> nicNames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nicNames);
        return NicSelectionCommandAsync(new IpcNicSelectParams { NicNames = nicNames.Count == 0 ? null : nicNames, UserConsent = true }, cancellationToken);
    }

    private async Task<NicSelectionCommandResult> NicSelectionCommandAsync(IpcNicSelectParams parameters, CancellationToken cancellationToken)
    {
        if (_disposed) return NicSelectionCommandResult.Fail("The service connection is closed.");

        NicSelectionCommandResult result;
        try
        {
            IpcNicSelection selection = await RequestAsync<IpcNicSelection>(IpcMethods.NicsSelect, cancellationToken, parameters).ConfigureAwait(false);
            result = NicSelectionCommandResult.Ok(selection);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = NicSelectionCommandResult.Fail(ex.Code == IpcErrorCode.UnknownMethod
                ? "This service version does not support NIC selection."
                : $"{ex.Code}: {ex.Message}", ex.Code);
        }
        catch (UnauthorizedAccessException)
        {
            result = NicSelectionCommandResult.Fail("Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = NicSelectionCommandResult.Fail($"Service unreachable: {ex.Message}");
        }

        // Reflect the new state (or the failure) in the dashboard right away.
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Fetches proxy.status; an older service (UnknownMethod) yields (null, false) instead of
    /// failing the whole refresh. Any other failure propagates like the other reads.
    /// </summary>
    private async Task<(IpcProxyStatusResult?, bool)> TryGetProxyStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await RequestAsync<IpcProxyStatusResult>(IpcMethods.ProxyStatus, cancellationToken).ConfigureAwait(false), true);
        }
        catch (IpcServiceException ex) when (ex.Code == IpcErrorCode.UnknownMethod)
        {
            return (null, false);
        }
    }

    // ---- per-application rules (VELO-103) -------------------------------------------------

    /// <summary>The rules, fetched only when the status reports a revision other than the last one.</summary>
    private async Task<IpcAppRulesResult?> GetAppRulesAsync(IpcStatusResult status, CancellationToken cancellationToken)
    {
        if (status.AppRulesRevision is null) return null; // a service without this feature is never asked
        if (_appRules is { } known && known.Revision == status.AppRulesRevision) return known;
        IpcAppRulesResult rules = await RequestAsync<IpcAppRulesResult>(IpcMethods.AppRules, cancellationToken).ConfigureAwait(false);
        _appRules = rules;
        return rules;
    }

    /// <summary>
    /// Replaces the rules. <paramref name="userConsent"/> is sent as it is. Never throws for service-side problems; pushes a fresh snapshot either way.
    /// </summary>
    public async Task<AppRulesCommandResult> SetAppRulesAsync(
        string baseRevision, IReadOnlyList<AppRouteRule> rules, bool userConsent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (_disposed) return new AppRulesCommandResult(false, null, "The service connection is closed.");

        AppRulesCommandResult result;
        try
        {
            _appRules = await RequestAsync<IpcAppRulesResult>(IpcMethods.AppRulesSet, cancellationToken,
                new IpcAppRulesSetParams { BaseRevision = baseRevision, Rules = rules, UserConsent = userConsent }).ConfigureAwait(false);
            result = new AppRulesCommandResult(true, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = new AppRulesCommandResult(false, ex.Code, $"{ex.Code}: {ex.Message}");
        }
        catch (UnauthorizedAccessException)
        {
            result = new AppRulesCommandResult(false, null, "Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = new AppRulesCommandResult(false, null, $"Service unreachable: {ex.Message}");
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // ---- balancing strategy (VELO-295) ----------------------------------------------------

    /// <summary>One run of the service process, as far as its status tells.</summary>
    private sealed record ServiceRun(int? ProcessId, string Version, TimeSpan StartedAt, bool KnowsStrategy)
    {
        // The uptime has whole seconds and its answer can be delayed by up to the request timeout.
        private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(10);

        public static ServiceRun Of(IpcStatusResult status) => new(status.Process?.ProcessId, status.Version,
            Stopwatch.GetElapsedTime(0) - TimeSpan.FromSeconds(status.UptimeSeconds), KnowsStrategy: false);

        public bool IsSameAs(ServiceRun other) => ProcessId == other.ProcessId && Version == other.Version
            && (StartedAt - other.StartedAt).Duration() < Tolerance;
    }

    /// <summary>
    /// The strategy; (null, null) from a service older than VELO-294. Such a service logs a warning for every
    /// unknown method, so it is asked only once per run, also by observations that overlap. Any other failure is
    /// returned as the error: it must not hide the status, NICs and statistics that were read (a slow save
    /// blocks this read alone).
    /// </summary>
    private async Task<(IpcEngineStrategyResult? Strategy, string? Error)> TryGetEngineStrategyAsync(
        ServiceRun run, CancellationToken cancellationToken)
    {
        try
        {
            if (_strategyRun is not { } known || !known.IsSameAs(run))
            {
                await _strategyProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Another observation may have got the answer in the meantime.
                    if (_strategyRun is not { } probed || !probed.IsSameAs(run))
                        return (await ReadEngineStrategyAsync(run, cancellationToken).ConfigureAwait(false), null);
                }
                finally
                {
                    _strategyProbe.Release();
                }
            }
            // Only the support is shared, never the state: it may have been saved since the other read.
            return _strategyRun is { KnowsStrategy: false } ? (null, null)
                : (await ReadEngineStrategyAsync(run, cancellationToken).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex is IpcServiceException ipc ? $"{ipc.Code}: {ipc.Message}" : ex.Message);
        }
    }

    private async Task<IpcEngineStrategyResult?> ReadEngineStrategyAsync(ServiceRun run, CancellationToken cancellationToken)
    {
        try
        {
            IpcEngineStrategyResult strategy = await RequestAsync<IpcEngineStrategyResult>(IpcMethods.EngineStrategy, cancellationToken).ConfigureAwait(false);
            _strategyRun = run with { KnowsStrategy = true };
            return strategy;
        }
        catch (IpcServiceException ex) when (ex.Code == IpcErrorCode.UnknownMethod)
        {
            _strategyRun = run;
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<EngineStrategySaveResult> SetEngineStrategyAsync(
        string baseRevision, string strategy, bool userConsent, CancellationToken cancellationToken = default)
    {
        if (_disposed) return new EngineStrategySaveResult(EngineStrategySaveOutcome.Refused, "The service connection is closed.");

        EngineStrategySaveResult result;
        try
        {
            await RequestAsync<IpcEngineStrategyResult>(IpcMethods.EngineStrategySet, cancellationToken,
                new IpcEngineStrategySetParams { BaseRevision = baseRevision, Strategy = strategy, UserConsent = userConsent }).ConfigureAwait(false);
            result = new EngineStrategySaveResult(EngineStrategySaveOutcome.Saved);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = new EngineStrategySaveResult(ex.Code switch
            {
                IpcErrorCode.Conflict => EngineStrategySaveOutcome.Conflict,
                // Also stands for an unusable answer, and the service may fail after it has written the file.
                IpcErrorCode.InternalError => EngineStrategySaveOutcome.Unknown,
                _ => EngineStrategySaveOutcome.Refused,
            }, $"{ex.Code}: {ex.Message}");
        }
        catch (UnauthorizedAccessException) // the pipe could not be opened, so nothing was sent
        {
            result = new EngineStrategySaveResult(EngineStrategySaveOutcome.Refused, "Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = new EngineStrategySaveResult(EngineStrategySaveOutcome.Unknown, ex.Message);
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static ServiceSnapshot Connected(
        IpcStatusResult status, EngineStatistics statistics, IpcProxyStatusResult? proxy, bool proxySupported,
        IpcNicListResult nics, IpcAppRulesResult? appRules,
        IpcEngineStrategyResult? strategy, string? strategyError) => new()
    {
        Availability = ServiceAvailability.Connected,
        IsAccelerationActive = status.AccelerationActive,
        Detail = status.Detail,
        Statistics = statistics,
        ServiceUptimeSeconds = status.UptimeSeconds,
        Proxy = proxy,
        ProxyControlSupported = proxySupported,
        // VELO-56: null on services older than the selection field — the GUI then disables the
        // selection controls rather than implying a mode the service does not report.
        NicSelection = nics.Selection,
        ServiceNics = nics.Nics,
        ProcessUsage = status.Process,
        AppRules = appRules,
        EngineStrategy = strategy,
        EngineStrategyError = strategyError,
    };

    // ---- request helpers ------------------------------------------------------------------

    private async Task<T> RequestAsync<T>(string method, CancellationToken cancellationToken, object? parameters = null)
    {
        IpcRequest request = new()
        {
            Id = Interlocked.Increment(ref _requestId),
            Method = method,
            Protocol = IpcProtocol.Version,
            Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, parameters.GetType(), IpcJson.Options),
        };

        IpcResponse response = await _transport.RequestAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.Protocol != IpcProtocol.Version)
        {
            throw new IpcServiceException(IpcErrorCode.ProtocolMismatch,
                $"Service speaks protocol version {response.Protocol}; this GUI speaks {IpcProtocol.Version}.");
        }

        if (!response.Ok)
        {
            if (response.Error is null)
                throw new IpcServiceException(IpcErrorCode.InternalError, "The service returned an empty error.");
            throw new IpcServiceException(response.Error.Code, response.Error.Message);
        }

        if (response.Result is not { } result)
            throw new IpcServiceException(IpcErrorCode.InternalError, "The service returned an empty result.");

        try
        {
            return result.Deserialize<T>(IpcJson.Options)
                ?? throw new IpcServiceException(IpcErrorCode.InternalError, $"Empty '{method}' result.");
        }
        catch (JsonException ex)
        {
            throw new IpcServiceException(IpcErrorCode.InternalError,
                $"Malformed '{method}' result from the service: {ex.Message}");
        }
    }

    /// <summary>Maps a transport/protocol failure onto the explicit GUI error contract.</summary>
    private static ServiceSnapshot MapFailure(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ErrorSnapshot(
            "Access denied: insufficient permissions for the service pipe. " +
            "Check the pipe ACL / run the GUI as the expected user."),
        IpcServiceException ipc => ErrorSnapshot($"Service error ({ipc.Code}): {ipc.Message}"),
        IpcProtocolException protocol => ErrorSnapshot($"Service error ({protocol.Code}): {protocol.Message}"),
        JsonException json => ErrorSnapshot($"Malformed response from the service: {json.Message}"),
        _ => ServiceSnapshot.Unavailable($"Service unreachable: {ex.Message}"),
    };

    private static ServiceSnapshot ErrorSnapshot(string detail) => new()
    {
        Availability = ServiceAvailability.Error,
        IsAccelerationActive = false,
        Detail = detail,
        Statistics = null,
    };

    /// <summary>
    /// Publishes an observation's snapshot through the round-4 guard and raises
    /// <see cref="SnapshotChanged"/> — outside the publish lock, and only when the publish
    /// actually won, so a stale observation raises no event at all (nothing changed).
    /// </summary>
    private void Push(long observation, ServiceSnapshot snapshot, IReadOnlyList<IpcNicInfo>? serviceNics = null)
    {
        if (!TryPublish(observation, snapshot, serviceNics)) return;
        SnapshotChanged?.Invoke(this, snapshot);
    }

    /// <summary>
    /// VELO-291 review round 4 (P2): replaces the published state only when the observation is
    /// not older than the newest one already published. State fields are updated atomically
    /// under <see cref="_publishLock"/> — including the service NIC list, which used to be
    /// assigned before the push and could therefore update while a newer state stood published.
    /// A stale observation (its IPC reads resolved after a newer observation published — e.g. a
    /// polling refresh that read "Running", stalled on the pipe, and finished after a proxy stop
    /// published "Disabled") is discarded entirely: it changes nothing, so the apply-time live
    /// re-check can never see a state that the stop already took down.
    /// </summary>
    private bool TryPublish(long observation, ServiceSnapshot snapshot, IReadOnlyList<IpcNicInfo>? serviceNics)
    {
        lock (_publishLock)
        {
            if (observation < _publishedSequence) return false;
            _publishedSequence = observation;
            _current = snapshot;
            if (serviceNics is not null) _serviceNicList = serviceNics;
            return true;
        }
    }

    private sealed class IpcServiceException : Exception
    {
        public IpcServiceException(IpcErrorCode code, string message) : base(message) => Code = code;

        public IpcErrorCode Code { get; }
    }
}
