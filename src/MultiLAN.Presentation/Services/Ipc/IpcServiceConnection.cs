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

    // VELO-297: published snapshots whose event is still to be raised. Observations and strategy reads publish
    // from different threads; the queue raises their events in the order of publishing, without holding the lock.
    private readonly Queue<(ServiceSnapshot Snapshot, TaskCompletionSource Raised)> _events = new();
    private bool _isRaising;

    // VELO-297: the balancing strategy is read beside the observations (all under _publishLock).
    private ServiceRun? _run;            // the newest observed run of the service
    private long _runNumber;             // counts the runs; published as ServiceSnapshot.ServiceRunNumber
    private long _stoppedObservation;    // observations up to this one started before the last stop, and read no strategy any more
    private StrategyRead? _strategyRead; // the newest read for that run; the answer of any other one is ignored
    private StrategyState? _strategy;    // what that run has answered; null = nothing yet
    private bool _runKnowsStrategy;      // it has answered at least once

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
    /// the failure onto Unavailable/Error per the contract above. Does not wait for the balancing
    /// strategy, which follows in a later snapshot. Only caller cancellation propagates (as
    /// <see cref="OperationCanceledException"/>).
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(IpcServiceConnection));

        long observation = Interlocked.Increment(ref _observationSequence);

        await PushAsync(observation, new ServiceSnapshot
        {
            Availability = ServiceAvailability.Connecting,
            Detail = "Connecting to the MultiLAN service...",
        }).ConfigureAwait(false);

        try
        {
            TimeSpan requested = Stopwatch.GetElapsedTime(0);
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);
            ServiceRun run = ServiceRun.Of(observation, requested, status);
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);
            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);
            IpcAppRulesResult? appRules = await GetAppRulesAsync(status, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            BeginStrategyRead(run, mustBeFresh: false, cancellationToken);
            await PushAsync(observation, Connected(status, statistics, proxy, proxySupported, nics, appRules), nics.Nics, run).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // caller cancelled; leave the current snapshot untouched
        }
        catch (Exception ex)
        {
            await PushAsync(observation, MapFailure(ex)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Re-fetches status, NIC list and statistics and pushes them at once; then waits for a balancing
    /// strategy that was requested after this call, which is pushed too. Same never-throw contract as
    /// <see cref="ConnectAsync"/>.
    /// </summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default) => ObserveAsync(waitForStrategy: true, cancellationToken);

    /// <summary>
    /// <see cref="RefreshAsync"/>; the polling loop and the commands that do not concern the strategy leave
    /// out the wait, so that a slow strategy read delays neither the next poll nor their result (VELO-297).
    /// </summary>
    private async Task ObserveAsync(bool waitForStrategy, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        long observation = Interlocked.Increment(ref _observationSequence);

        try
        {
            TimeSpan requested = Stopwatch.GetElapsedTime(0);
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);
            ServiceRun run = ServiceRun.Of(observation, requested, status);

            // VELO-56: re-fetch the NIC list on every refresh (it is a cheap local read on
            // the service), so per-NIC health — link down, cooldown, rejoin — and the current
            // NIC selection reach the dashboard without a reconnect. The list is published
            // together with the snapshot (round 4 guard), never before it.
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);

            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);
            IpcAppRulesResult? appRules = await GetAppRulesAsync(status, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            BeginStrategyRead(run, mustBeFresh: waitForStrategy, cancellationToken);
            await PushAsync(observation, Connected(status, statistics, proxy, proxySupported, nics, appRules), nics.Nics, run).ConfigureAwait(false);
            if (waitForStrategy) await WaitForStrategyAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Polling cancelled (stop/dispose): expected, nothing to push.
        }
        catch (Exception ex)
        {
            await PushAsync(observation, MapFailure(ex)).ConfigureAwait(false);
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
    /// <see cref="ObserveAsync"/>, so a service that starts later is picked up automatically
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
                        await ObserveAsync(waitForStrategy: false, token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // ObserveAsync maps every service-side failure onto a snapshot and
                        // only propagates caller cancellation, which breaks the loop above.
                        // This catch is defense-in-depth for the polling loop only.
                    }
                }
            });
        }
    }

    /// <summary>Stops the background refresh loop and a strategy read still under way (idempotent).</summary>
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
        StrategyRead? read;
        lock (_publishLock)
        {
            read = DetachStrategyRead();
            // A refresh that is waiting for this read, or has not come as far yet, must not ask again.
            _stoppedObservation = Interlocked.Read(ref _observationSequence);
        }
        read?.Cancel();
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
        await ObserveAsync(waitForStrategy: false, cancellationToken).ConfigureAwait(false);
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
        await ObserveAsync(waitForStrategy: false, cancellationToken).ConfigureAwait(false);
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

        await ObserveAsync(waitForStrategy: false, cancellationToken).ConfigureAwait(false);
        return result;
    }

    // ---- balancing strategy (VELO-295) ----------------------------------------------------

    /// <summary>One run of the service process, as far as the status read by an observation tells.</summary>
    /// <param name="Requested">When the status was requested; the service read its uptime between this and <paramref name="Answered"/>.</param>
    private sealed record ServiceRun(long Observation, int? ProcessId, string Version, long UptimeSeconds, TimeSpan Requested, TimeSpan Answered)
    {
        // The uptime has whole seconds and its answer can be delayed by up to the request timeout.
        private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(10);

        public static ServiceRun Of(long observation, TimeSpan requested, IpcStatusResult status) => new(
            observation, status.Process?.ProcessId, status.Version, status.UptimeSeconds, requested, Stopwatch.GetElapsedTime(0));

        private TimeSpan StartedAt => Answered - TimeSpan.FromSeconds(UptimeSeconds);

        public bool IsSameAs(ServiceRun other) => ProcessId == other.ProcessId && Version == other.Version
            && (StartedAt - other.StartedAt).Duration() < Tolerance
            && !HasFallenSince(other) && !other.HasFallenSince(this);

        /// <summary>
        /// The uptime never falls within a run; this alone reveals a quick restart when no process is reported. It says
        /// nothing when the two requests overlapped: the service may have answered them in either order.
        /// </summary>
        private bool HasFallenSince(ServiceRun earlier) => Requested >= earlier.Answered && UptimeSeconds < earlier.UptimeSeconds;
    }

    /// <summary>A finished strategy read; neither a result nor an error = the service is older than VELO-294.</summary>
    private sealed record StrategyState(IpcEngineStrategyResult? Result, string? Error)
    {
        public bool IsUnsupported => Result is null && Error is null;
    }

    /// <summary>One request for the strategy, started by the given observation.</summary>
    private sealed class StrategyRead(long observation, CancellationToken cancellationToken)
    {
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Observation => observation;
        public CancellationToken Token => _cancellation.Token;

        /// <summary>Completes, without ever failing, once the answer has been pushed or given up.</summary>
        public Task Finished => _finished.Task;

        /// <summary>Runs continuations, so never call it under the publish lock.</summary>
        public void Cancel()
        {
            try { _cancellation.Cancel(); }
            catch (ObjectDisposedException) { } // finished in the meantime
        }

        public void Finish()
        {
            _finished.TrySetResult();
            _cancellation.Dispose();
        }
    }

    /// <summary>
    /// Makes sure that the strategy of this run is being read, and returns the read to wait for; null when there is
    /// none (older service, outdated observation, polling stopped since, closed connection). At most one read is under way: an observation
    /// joins it, unless it needs an answer requested after its own start (<paramref name="mustBeFresh"/>). Even then
    /// it joins the first read of a run, because a service older than VELO-294 logs a warning for every unknown
    /// method and must be asked only once. A read for an earlier run is given up.
    /// </summary>
    private StrategyRead? BeginStrategyRead(ServiceRun run, bool mustBeFresh, CancellationToken cancellationToken)
    {
        StrategyRead? outdated = null;
        StrategyRead read;
        lock (_publishLock)
        {
            if (_disposed || run.Observation <= _stoppedObservation) return null;
            bool isSameRun = _run is not null && _run.IsSameAs(run);
            if (_run is null || run.Observation >= _run.Observation)
            {
                _run = run;
                if (!isSameRun)
                {
                    _runNumber++;
                    outdated = DetachStrategyRead();
                    _strategy = null;
                    _runKnowsStrategy = false;
                }
            }
            else if (!isSameRun)
            {
                return null; // a newer observation has already seen the next run
            }

            // The connection has been lost, or is being made again, since this observation started.
            if (run.Observation < _publishedSequence && _current.Availability != ServiceAvailability.Connected) return null;
            if (_strategy is { IsUnsupported: true }) return null;

            if (_strategyRead is { } existing)
            {
                if (existing.Observation >= run.Observation) return existing;
                if (!existing.Finished.IsCompleted)
                {
                    if (!mustBeFresh || !_runKnowsStrategy) return existing;
                    outdated = DetachStrategyRead();
                }
            }
            _strategyRead = read = new StrategyRead(run.Observation, cancellationToken);
        }
        outdated?.Cancel();
        _ = ReadStrategyAsync(read);
        return read;
    }

    /// <summary>Waits for an answer that was requested after the observation of <paramref name="run"/> had started.</summary>
    private async Task WaitForStrategyAsync(ServiceRun run, CancellationToken cancellationToken)
    {
        // Usually one round. Another one follows a joined first read, or a read that was given up for a newer one.
        while (BeginStrategyRead(run, mustBeFresh: true, cancellationToken) is { } read)
        {
            await read.Finished.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_publishLock)
                if (read == _strategyRead && read.Observation >= run.Observation) return;
        }
    }

    /// <summary>
    /// Never throws. A failure becomes the state's error: it must not hide the status, NICs and statistics
    /// (a slow save blocks this read alone).
    /// </summary>
    private async Task ReadStrategyAsync(StrategyRead read)
    {
        try
        {
            StrategyState state;
            try
            {
                // WaitAsync: a transport that is slow to cancel must not hold up whoever waits for this read.
                state = new(await RequestAsync<IpcEngineStrategyResult>(IpcMethods.EngineStrategy, read.Token)
                    .WaitAsync(read.Token).ConfigureAwait(false), null);
            }
            catch (Exception) when (read.Token.IsCancellationRequested)
            {
                lock (_publishLock)
                    if (read == _strategyRead) DetachStrategyRead();
                return;
            }
            catch (IpcServiceException ex)
            {
                state = new(null, ex.Code == IpcErrorCode.UnknownMethod ? null : $"{ex.Code}: {ex.Message}");
            }
            catch (Exception ex)
            {
                state = new(null, ex.Message);
            }
            await PushStrategyAsync(read, state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MultiLAN] showing the balancing strategy failed: {ex.Message}"); // a subscriber threw
        }
        finally
        {
            read.Finish();
        }
    }

    /// <summary>Adds the answer to the published snapshot, unless the read has been given up.</summary>
    private Task PushStrategyAsync(StrategyRead read, StrategyState state)
    {
        Task raised;
        lock (_publishLock)
        {
            if (read != _strategyRead || read.Token.IsCancellationRequested) return Task.CompletedTask;
            _strategy = state;
            _runKnowsStrategy |= state.Result is not null;
            // The observation that started this read is about to publish, and will include the answer.
            if (_publishedSequence < read.Observation || _current.Availability != ServiceAvailability.Connected) return Task.CompletedTask;

            ServiceSnapshot updated = WithStrategy(_current, state);
            if (ShowsSameStrategy(_current, updated)) return Task.CompletedTask; // the usual poll: nothing to redraw
            _current = updated;
            raised = EnqueueEvent(updated);
        }
        RaiseEvents();
        return raised;
    }

    /// <summary>Call under <see cref="_publishLock"/>, and cancel the returned read after leaving it.</summary>
    private StrategyRead? DetachStrategyRead()
    {
        StrategyRead? read = _strategyRead;
        _strategyRead = null;
        return read;
    }

    private static ServiceSnapshot WithStrategy(ServiceSnapshot snapshot, StrategyState? state) => snapshot with
    {
        EngineStrategy = state?.Result,
        EngineStrategyError = state?.Error,
        IsEngineStrategyPending = state is null,
    };

    private static bool ShowsSameStrategy(ServiceSnapshot a, ServiceSnapshot b)
        => a.IsEngineStrategyPending == b.IsEngineStrategyPending && a.EngineStrategyError == b.EngineStrategyError
            && JsonSerializer.Serialize(a.EngineStrategy, IpcJson.Options) == JsonSerializer.Serialize(b.EngineStrategy, IpcJson.Options);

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
        IpcNicListResult nics, IpcAppRulesResult? appRules) => new()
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
    /// The task completes once the event has been raised.
    /// </summary>
    /// <param name="run">The run a connected snapshot describes; its strategy, as far as known, is added.</param>
    private Task PushAsync(long observation, ServiceSnapshot snapshot, IReadOnlyList<IpcNicInfo>? serviceNics = null, ServiceRun? run = null)
    {
        StrategyRead? outdated = null;
        Task raised;
        lock (_publishLock)
        {
            if (run is not null)
            {
                bool isNewestRun = _run is not null && _run.IsSameAs(run);
                snapshot = WithStrategy(snapshot, isNewestRun ? _strategy : null) with { ServiceRunNumber = isNewestRun ? _runNumber : null };
            }
            if (!TryPublish(observation, snapshot, serviceNics)) return Task.CompletedTask;
            if (run is null)
            {
                // Not connected: what was read, or is still being read, must not reappear after a reconnect.
                // That a run does not support the strategy stays known, so that it is not asked again.
                if (_strategy is { IsUnsupported: false }) _strategy = null;
                if (_strategyRead?.Observation <= observation) outdated = DetachStrategyRead();
            }
            raised = EnqueueEvent(snapshot);
        }
        outdated?.Cancel();
        RaiseEvents();
        return raised;
    }

    /// <summary>Call under <see cref="_publishLock"/>, then <see cref="RaiseEvents"/> after leaving it.</summary>
    private Task EnqueueEvent(ServiceSnapshot snapshot)
    {
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Enqueue((snapshot, raised));
        return raised.Task;
    }

    /// <summary>Raises the queued events; returns at once when another thread is already doing so.</summary>
    private void RaiseEvents()
    {
        lock (_publishLock)
        {
            if (_isRaising) return;
            _isRaising = true;
        }
        while (true)
        {
            (ServiceSnapshot Snapshot, TaskCompletionSource Raised) next;
            lock (_publishLock)
            {
                if (!_events.TryDequeue(out next))
                {
                    _isRaising = false;
                    return;
                }
            }
            try
            {
                SnapshotChanged?.Invoke(this, next.Snapshot);
                next.Raised.SetResult();
            }
            catch (Exception ex)
            {
                next.Raised.SetException(ex); // for whoever published it
            }
        }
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
