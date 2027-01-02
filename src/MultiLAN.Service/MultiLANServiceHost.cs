using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Health;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using MultiLAN.Service.Apps;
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
/// Event-driven re-detection (VELO-60, docs/adr/0015): when an <see cref="INicChangeSignal"/>
/// is injected (production wires <see cref="SystemNicChangeSignal"/>), its notifications
/// trigger an immediate re-detection through the very same refresh path as the periodic
/// loop — NIC adds/removes and link changes reach the health tracker and the engine
/// session without waiting for the next tick. Notifications are triggers only (no state):
/// bursts coalesce into one refresh, stale/out-of-order notifications are harmless
/// because the fresh detection is the source of truth, flap damping stays with the health
/// tracker, and notifications after stop are dropped. The periodic refresh remains the
/// fallback for changes an OS event source coalesces or misses. All refresh triggers
/// (start, periodic, manual, event) are serialised, so detection/observation/rebuild never
/// interleave across threads.
///
/// Power-resume re-detection (VELO-69, docs/adr/0016): an injected <see cref="IPowerResumeSignal"/>
/// (production wires <see cref="SystemPowerResumeSignal"/> — the OS suspend/resume +
/// power-setting notifications) feeds the <b>same</b> event path: its notifications set the
/// same pending flag and drain through the same coalescing task and refresh gate, so a
/// resume (or a resume mixed with NIC change notifications) re-detects immediately with
/// the identical burst-coalescing, post-stop-dropping and serialisation rules. Suspend
/// notices never surface (there is nothing to re-detect before the machine goes down);
/// the periodic refresh remains the fallback for a resume the OS notification misses.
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
public sealed class MultiLANServiceHost : IAsyncDisposable, INicSelectionControl
{
    private readonly MultiLANServiceOptions _options;
    private readonly ILogger<MultiLANServiceHost> _logger;
    private readonly NicInventoryMonitor _monitor;
    private readonly NicHealthMonitor _healthMonitor;
    private readonly EngineSession _engineSession;
    private readonly ProxyController _proxy;
    private readonly IpcServer _ipcServer;
    private readonly NicSelectionPolicy _selection = new();
    private readonly AppRulesStore _appRules;
    private readonly EngineStrategyStore _engineStrategy;
    private readonly Stopwatch _uptime = new();
    private readonly INicChangeSignal? _changeSignal; // VELO-60; owned by the creator, never disposed here
    private readonly IPowerResumeSignal? _powerResumeSignal; // VELO-69; owned by the creator, never disposed here

    private volatile IpcServiceState _state = IpcServiceState.Stopped;
    private volatile TaskCompletionSource _ipcFailed = NewIpcFailedSource();
    private CancellationTokenSource? _refreshLoopCts;
    private Task? _refreshLoop;

    // Serialises every refresh trigger (start path, periodic loop, manual RefreshNow,
    // VELO-60 change-signal path): detection, health observation and engine rebuild must
    // not interleave across threads. Nobody holding this lock waits on anything the other
    // lock holders wait on (the proxy gate is only ever acquired underneath it), so the
    // ordering cannot deadlock.
    private readonly object _refreshGate = new();

    // VELO-60/69 event-signal path (NIC changes + power resume): notifications set
    // _eventRefreshPending; one drain task turns pending notifications into refreshes (a
    // burst coalesces into as few refreshes as the timing allows). Both fields are guarded
    // by _eventPathLock; the flag/check/set sequence under that single lock is what makes
    // a lost wakeup impossible.
    private readonly object _eventPathLock = new();
    private bool _eventRefreshPending;
    private PowerNotificationBatch? _pendingPowerNotifications; // VELO-323; always null when no refresh is pending
    private bool _eventPathActive;
    private bool _eventPathStopped = true; // inactive until the first StartAsync
    private Task? _eventDrainTask;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// The resume-family notifications one event refresh answers (VELO-323). The wall clock can
    /// be corrected right after a resume, so the delay is measured from the timestamp.
    /// </summary>
    private readonly record struct PowerNotificationBatch(int Count, DateTimeOffset FirstAt, long FirstTimestamp);

    /// <param name="options">Host/IPC configuration; null = defaults. Validated here.</param>
    /// <param name="loggerFactory">Logging; null = no-op logger.</param>
    /// <param name="adapterSource">NIC enumeration seam; null = the live OS source. Tests inject synthetic sources.</param>
    /// <param name="adapterFilterOptions">NIC filter policy; null = Core defaults.</param>
    /// <param name="engineFactory">Engine creation seam; null = default <see cref="MultiLAN.Core.Engine.ConnectionEngine"/> factory. Tests inject scripted engines.</param>
    /// <param name="pipeFactory">IPC pipe creation seam; null = default (ACL-restricted on Windows). Tests inject pre-created/failing pipes.</param>
    /// <param name="acceptRetryDelay">Accept-loop retry delay seam; null = <see cref="MultiLANServiceOptions.AcceptLoopRetryDelay"/>.</param>
    /// <param name="timeProvider">Clock seam for the NIC health tracker (VELO-15); null = system time. Tests inject a manual clock to verify cooldowns deterministically.</param>
    /// <param name="proxyPolicyFactory">Local proxy destination-policy seam (VELO-31); null = production policy (built-in exclusions + Windows route check). Loopback tests disable the built-in exclusions.</param>
    /// <param name="nicChangeSignal">
    /// Event-driven re-detection seam (VELO-60): when set, the host subscribes while
    /// running and turns every notification into an immediate refresh (coalesced). The
    /// host never disposes an injected signal — its creator owns it. Null (default) =
    /// periodic-only re-detection, exactly the pre-VELO-60 behaviour.
    /// </param>
    /// <param name="powerResumeSignal">
    /// Power-resume re-detection seam (VELO-69): when set, the host subscribes while
    /// running and turns every resume notification into an immediate refresh through
    /// the <b>same</b> coalescing event path as <paramref name="nicChangeSignal"/>
    /// (identical burst/post-stop/serialisation rules). The host never disposes an
    /// injected signal — its creator owns it. Null (default) = no power-resume path,
    /// exactly the pre-VELO-69 behaviour.
    /// </param>
    public MultiLANServiceHost(
        MultiLANServiceOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        INetworkAdapterSource? adapterSource = null,
        AdapterFilterOptions? adapterFilterOptions = null,
        EngineSession.EngineFactory? engineFactory = null,
        Func<NamedPipeServerStream>? pipeFactory = null,
        Func<TimeSpan>? acceptRetryDelay = null,
        TimeProvider? timeProvider = null,
        ProxyController.PolicyFactory? proxyPolicyFactory = null,
        INicChangeSignal? nicChangeSignal = null,
        IPowerResumeSignal? powerResumeSignal = null)
    {
        _options = (options ?? new MultiLANServiceOptions()).Validate();
        ILoggerFactory factories = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = factories.CreateLogger<MultiLANServiceHost>();

        _monitor = new NicInventoryMonitor(
            adapterSource ?? new SystemNetworkAdapterSource(), adapterFilterOptions);
        _changeSignal = nicChangeSignal;
        _powerResumeSignal = powerResumeSignal;
        _timeProvider = timeProvider ?? TimeProvider.System;

        // One health tracker for the host's whole lifetime: it survives engine-session
        // rebuilds (inventory changes) and is shared with every engine it creates, so
        // health state only shapes new-connection selection (docs/adr/0008).
        _healthMonitor = new NicHealthMonitor(_options.NicHealth, timeProvider);

        // VELO-294: the saved strategy is applied here only, i.e. once per service start.
        _engineStrategy = new EngineStrategyStore(_options.EngineStrategyFile, _options.Engine,
            factories.CreateLogger<EngineStrategyStore>());
        _engineSession = new EngineSession(_engineStrategy.EffectiveOptions,
            factories.CreateLogger<EngineSession>(), engineFactory, _healthMonitor.Tracker);

        _proxy = new ProxyController(_engineSession, factories.CreateLogger<ProxyController>(), proxyPolicyFactory);

        _appRules = new AppRulesStore(_options.AppRulesFile, factories.CreateLogger<AppRulesStore>(),
            () => _monitor.GetAll().Where(a => a.IsVirtual).Select(a => a.Name));

        var processor = new IpcRequestProcessor(
            BuildStatus, BuildNicList, () => _engineSession.Snapshot(),
            factories.CreateLogger<IpcRequestProcessor>(), _proxy, this, _appRules, _engineStrategy);
        _ipcServer = new IpcServer(_options, processor,
            factories.CreateLogger<IpcServer>(), pipeFactory, acceptRetryDelay);
        _ipcServer.FatalError += OnIpcFatalError;
    }

    /// <summary>Current lifecycle state.</summary>
    public IpcServiceState State => _state;

    /// <summary>Raised on every state transition.</summary>
    public event EventHandler<IpcServiceState>? StateChanged;

    /// <summary>
    /// Completes when the IPC server of the current start gave up for good (VELO-87). A
    /// transient fault that a retry fixes, a client disconnect and a normal stop never
    /// complete it. The host cannot recover from this by itself: the process owner is
    /// expected to stop the host and exit abnormally. Renewed by every <see cref="StartAsync"/>.
    /// </summary>
    public Task IpcFailed => _ipcFailed.Task;

    /// <summary>The service-hosted local proxy (VELO-31). Disabled until enabled over IPC.</summary>
    public ProxyController Proxy => _proxy;

    /// <summary>The IPC pipe name in use (diagnostics/tests).</summary>
    public string PipeName => _options.PipeName;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_state is not (IpcServiceState.Stopped or IpcServiceState.Error))
            throw new InvalidOperationException($"Cannot start from state {_state}.");

        _ipcFailed = NewIpcFailedSource();
        SetState(IpcServiceState.Starting);
        cancellationToken.ThrowIfCancellationRequested();
        _uptime.Restart();

        try
        {
            RefreshNow(); // first detection; also seeds the engine session
            StartRefreshLoop();
            SubscribeChangeSignal(); // VELO-60/69: immediate re-detection while running

            await _ipcServer.StartAsync(cancellationToken);
            SetState(IpcServiceState.Running);

            _logger.LogInformation(
                "MultiLAN service host started (version {Version}, pipe '{PipeName}', {CandidateCount} candidate NIC(s), engine {EngineState})",
                ServiceVersion, PipeName, _monitor.GetCandidates().Count,
                _engineSession.HasEngine ? "active" : $"inactive ({_engineSession.Detail})");
            LogPowerSignalRegistration(); // VELO-74: the power-notification registration result — always exactly one line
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
            Process = ReadProcessUsage(),
            AppRulesRevision = _appRules.Get().Revision,
        };
    }

    /// <summary>This process's resource counters, or null when the OS does not provide them.</summary>
    private IpcProcessUsage? ReadProcessUsage()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            return new IpcProcessUsage
            {
                ProcessId = process.Id,
                CpuTimeMilliseconds = process.TotalProcessorTime.TotalMilliseconds,
                ClockMilliseconds = Stopwatch.GetElapsedTime(0).TotalMilliseconds,
                ProcessorCount = Environment.ProcessorCount,
                // Not process.WorkingSet64: that lists every process on the machine into a buffer
                // of our own, and the reading then includes that buffer (~1.6 MiB, VELO-281).
                WorkingSetBytes = Environment.WorkingSet,
            };
        }
        catch (Exception ex)
        {
            // Diagnostics only: the status response must still be answered.
            _logger.LogDebug(ex, "Reading the process resource counters failed");
            return null;
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken, IpcServiceState? fromState = null)
    {
        _logger.LogInformation("MultiLAN service host stopping from state {State}", fromState ?? _state);

        // Order matters: stop accepting first, then the event-signal path (VELO-60/69:
        // no event-triggered refresh may still be running before the engine goes away),
        // then the refresh loop, then the proxy (releases its port and stops using the
        // engine), then the engine.
        await _ipcServer.StopAsync(cancellationToken);
        StopChangeSignalPath();
        StopRefreshLoop();
        await _proxy.StopAsync(CancellationToken.None);
        await _engineSession.DisposeAsync();

        _logger.LogInformation("MultiLAN service host stopped (no Windows network configuration was changed)");
    }

    // ---- Event-signal path (VELO-60 NIC changes + VELO-69 power resume) ------------------

    /// <summary>
    /// Subscribes the coalescing event path while the host runs — whichever of the two
    /// signals (NIC change, power resume) was injected. Idempotent per start; the
    /// matching unsubscribe happens in <see cref="StopChangeSignalPath"/>.
    /// </summary>
    private void SubscribeChangeSignal()
    {
        lock (_eventPathLock)
        {
            _eventPathStopped = false;
            _pendingPowerNotifications = null; // one the previous lifetime never answered is not this one's
            if (_changeSignal is not null) _changeSignal.Changed += OnNicChangeSignal;
            if (_powerResumeSignal is not null) _powerResumeSignal.Resumed += OnPowerResumeSignal;
        }
    }

    /// <summary>
    /// Unsubscribes both signals and waits (bounded, like the refresh loop) for an
    /// in-flight event-triggered refresh to finish, so no refresh can touch the engine
    /// session after it is disposed. Notifications that arrive after this point are
    /// dropped by the handlers — they must never resurrect a stopped host's work.
    /// </summary>
    private void StopChangeSignalPath()
    {
        Task? drain;
        lock (_eventPathLock)
        {
            _eventPathStopped = true;
            drain = _eventDrainTask;
            _eventDrainTask = null;
            if (_changeSignal is not null)
            {
                try { _changeSignal.Changed -= OnNicChangeSignal; }
                catch (Exception ex) { _logger.LogWarning(ex, "Unsubscribing from the NIC change signal failed"); }
            }
            if (_powerResumeSignal is not null)
            {
                try { _powerResumeSignal.Resumed -= OnPowerResumeSignal; }
                catch (Exception ex) { _logger.LogWarning(ex, "Unsubscribing from the power-resume signal failed"); }
            }
        }

        if (drain is null) return;
        try
        {
            drain.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The drain swallows its own exceptions; anything here is a stop-race artifact.
        }
    }

    /// <summary>
    /// The <see cref="INicChangeSignal.Changed"/> handler: marks a refresh pending and
    /// starts the drain task if none is running. Never throws (a faulty notification path
    /// must not take down the OS event source — the periodic refresh is the fallback) and
    /// drops notifications after stop.
    /// </summary>
    private void OnNicChangeSignal(object? sender, EventArgs eventArgs)
        => EnqueueEventRefresh("NIC change", isPowerNotification: false);

    /// <summary>
    /// The <see cref="IPowerResumeSignal.Resumed"/> handler (VELO-69): identical rules to
    /// <see cref="OnNicChangeSignal"/> — same pending flag, same drain, same gate — so a
    /// resume re-detects immediately and a resume mixed with NIC change notifications
    /// coalesces into the same bounded refreshes.
    /// </summary>
    private void OnPowerResumeSignal(object? sender, EventArgs eventArgs)
        => EnqueueEventRefresh("power resume", isPowerNotification: true);

    /// <summary>
    /// VELO-74 (closes the VELO-72 finding F1 — runbook 付録E.2): reports the
    /// power-notification registration outcome as exactly ONE line in the startup log,
    /// so the runbook §10.3 step 2 check ("no failure recorded in the startup log")
    /// becomes a real check instead of a vacuous one. <c>WindowsPowerNotificationSource</c>
    /// has always recorded native registration failures in its <c>Failure</c> diagnostic
    /// and degraded to "no source" without throwing (fail-safe, docs/adr/0016 決定 2.4) —
    /// this is what consumes that diagnostic (via <see cref="IPowerResumeSignalDiagnostics"/>):
    /// <list type="bullet">
    /// <item>registration failed → <b>Warning</b> carrying the recorded reason
    /// (grep marker: "Power notification registration FAILED");</item>
    /// <item>registered cleanly → <b>Information</b> naming both registrations
    /// (grep marker: "Power notification registration succeeded");</item>
    /// <item>no platform source (non-Windows / synthetic) → <b>Information</b> saying so
    /// honestly — never a success claim (grep marker: "Power notification source not wired");</item>
    /// <item>no signal wired, or a signal without the diagnostics surface (custom
    /// embedding) → Debug only: the production path always wires
    /// <see cref="SystemPowerResumeSignal"/>, so neither branch occurs in service/console runs.</item>
    /// </list>
    /// VELO-90: when a platform source exists, one "Power notification API result" line per
    /// native call follows (Warning for a failure) with the API, status, error code and
    /// whether the periodic fallback is running as separate structured properties.
    /// This line reports the REGISTRATION outcome only — whether the OS ever delivers the
    /// messages stays the §10 real-sleep verification (docs/adr/0016 honest boundary).
    /// </summary>
    private void LogPowerSignalRegistration()
    {
        if (_powerResumeSignal is null)
        {
            _logger.LogDebug("No power-resume signal is wired; periodic NIC re-detection is the only re-detection trigger.");
            return;
        }

        if (_powerResumeSignal is not IPowerResumeSignalDiagnostics diagnostics)
        {
            _logger.LogDebug("The wired power-resume signal exposes no registration diagnostics; no registration outcome is reported.");
            return;
        }

        if (!diagnostics.HasPlatformSource)
        {
            _logger.LogInformation(
                "Power notification source not wired on this platform ({Platform}); resume-triggered re-detection is inactive and the periodic NIC refresh remains the fallback",
                Environment.OSVersion.Platform);
            return;
        }

        if (diagnostics.PlatformSourceFailure is { } failure)
        {
            _logger.LogWarning(
                "Power notification registration FAILED: {Failure} Resume-triggered NIC re-detection is {ResumePath}; the periodic NIC refresh remains the fallback (docs/adr/0016 — fail-safe by design)",
                failure, IsResumePathPartiallyActive(diagnostics.RegistrationResults) ? "only partially available" : "unavailable");
        }
        else
        {
            _logger.LogInformation(
                "Power notification registration succeeded (RegisterSuspendResumeNotification + RegisterPowerSettingNotification[console display state]); resume events trigger immediate NIC re-detection (periodic refresh remains the fallback)");
        }

        bool fallbackActive = _refreshLoop is { IsCompleted: false };
        foreach (PowerNotificationRegistrationResult result in diagnostics.RegistrationResults)
        {
            _logger.Log(
                result.Status == PowerNotificationRegistrationStatus.Failed ? LogLevel.Warning : LogLevel.Information,
                "Power notification API result: Api={Api} Status={Status} Win32Error={Win32Error} ExceptionType={ExceptionType} PeriodicFallbackActive={PeriodicFallbackActive}",
                result.Api, result.Status, result.Win32Error?.ToString(CultureInfo.InvariantCulture) ?? "none",
                result.ExceptionType ?? "none", fallbackActive);
        }
    }

    /// <summary>
    /// True when exactly one of the two independent notification registrations failed: the
    /// other still delivers. Any other failure (window, message loop) and any exception
    /// (it ends the pump thread) stops both.
    /// </summary>
    private static bool IsResumePathPartiallyActive(IReadOnlyList<PowerNotificationRegistrationResult> results)
    {
        static bool IsNotification(PowerNotificationRegistrationResult result)
            => result.Api is PowerNotificationApis.SuspendResume or PowerNotificationApis.PowerSetting;

        return results.Any(r => IsNotification(r) && r.Status == PowerNotificationRegistrationStatus.Succeeded)
            && results.All(r => r.ExceptionType is null
                && (IsNotification(r) || r.Status == PowerNotificationRegistrationStatus.Succeeded));
    }

    /// <summary>
    /// Marks a refresh pending and starts the drain task if none is running. Never throws
    /// (a faulty notification path must not take down the OS event source — the periodic
    /// refresh is the fallback) and drops notifications after stop. <paramref name="source"/>
    /// names the signal in the failure log only; the refresh itself is labelled "event"
    /// because a burst may mix sources and the drain coalesces them by design. Power
    /// notifications are also counted, so the refresh that answers them can say so (VELO-323).
    /// </summary>
    private void EnqueueEventRefresh(string source, bool isPowerNotification)
    {
        try
        {
            lock (_eventPathLock)
            {
                if (_eventPathStopped) return; // notification after stop: dropped
                _eventRefreshPending = true;
                if (isPowerNotification)
                {
                    _pendingPowerNotifications = _pendingPowerNotifications is { } batch
                        ? batch with { Count = batch.Count + 1 }
                        : new PowerNotificationBatch(1, _timeProvider.GetUtcNow(), _timeProvider.GetTimestamp());
                }
                if (_eventPathActive) return; // the drain task will pick the notification up
                _eventPathActive = true;
                _eventDrainTask = Task.Run(DrainEventRefreshesAsync);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Source}-signal handling failed; the periodic refresh remains the fallback", source);
        }
    }

    /// <summary>
    /// Turns pending notifications into refreshes until none is pending (a burst of
    /// notifications collapses into as few refreshes as the timing allows — the observed
    /// inventory is idempotent, so extra refreshes would only cost detection time).
    /// Refreshes run through the shared gate, serialised with periodic/manual triggers.
    /// </summary>
    private async Task DrainEventRefreshesAsync()
    {
        try
        {
            while (true)
            {
                PowerNotificationBatch? powerNotifications;
                lock (_eventPathLock)
                {
                    if (_eventPathStopped || !_eventRefreshPending)
                    {
                        _eventPathActive = false;
                        return;
                    }
                    _eventRefreshPending = false;
                    powerNotifications = _pendingPowerNotifications;
                    _pendingPowerNotifications = null;
                }

                TryRefresh("event", powerNotifications); // never throws (TryRefresh contains its failures)
            }
        }
        catch (Exception ex)
        {
            lock (_eventPathLock) _eventPathActive = false;
            _logger.LogError(ex, "Event-signal refresh drain crashed; the periodic refresh remains the fallback");
        }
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

    private void TryRefresh(string trigger, PowerNotificationBatch? powerNotifications = null)
    {
        // VELO-60/69: every trigger (start, periodic, manual, event-signal — NIC change or
        // power resume) serialises here. The body blocks on the proxy gate for rebuilds;
        // nothing that holds the proxy gate ever waits for this lock, so the ordering
        // cannot deadlock.
        lock (_refreshGate)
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
                    ApplyEffectiveInventoryAsync().GetAwaiter().GetResult();
                    if (result.BindingsChanged)
                        _logger.LogInformation(
                            "NIC inventory changed ({Trigger}): {CandidateCount} candidate(s), {EffectiveCount} usable for new connections ({Mode})",
                            trigger, result.Candidates.Count, _engineSession.Current.Bindings.Count, _selection.Mode);
                }
                else
                {
                    // Enabled-but-not-listening (WaitingForNics / Faulted) is retried every refresh.
                    _proxy.EnsureRunningAsync().GetAwaiter().GetResult();
                }

                if (powerNotifications is { } batch)
                    LogPowerResumeRefresh(batch, result.BindingsChanged);
            }
            catch (Exception ex)
            {
                // Keep serving the previous inventory; detection failures are transient
                // (adapter enumeration can fail while a NIC is re-registering).
                _logger.LogError(ex, "NIC detection failed ({Trigger}); keeping the previous inventory", trigger);
            }
        }
    }

    /// <summary>
    /// VELO-323: one line per completed refresh that answered a power notification, also when
    /// the NICs are unchanged (the usual resume), so it can be told apart from the periodic
    /// fallback. The times are this process's own: when it received the first notification and
    /// how long the refresh took from there, not when the machine woke up. The signal carries no
    /// kind, so a display on/off looks the same as a resume (docs/adr/0016).
    /// </summary>
    private void LogPowerResumeRefresh(PowerNotificationBatch batch, bool bindingsChanged)
        => _logger.LogInformation(
            "NIC re-detection completed (power resume or display state notification): NotificationCount={NotificationCount} FirstNotifiedAtUtc={FirstNotifiedAtUtc} ElapsedMs={ElapsedMs} BindingsChanged={BindingsChanged}",
            batch.Count,
            batch.FirstAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            (long)_timeProvider.GetElapsedTime(batch.FirstTimestamp).TotalMilliseconds,
            bindingsChanged);

    private void OnIpcFatalError()
    {
        if (_state == IpcServiceState.Running)
        {
            _logger.LogCritical("Transitioning to Error: the IPC server gave up");
            SetState(IpcServiceState.Error);
        }

        // Signalled whatever the state is: the accept loop can give up before StartAsync has
        // reached Running, and that failure must not be lost.
        _ipcFailed.TrySetResult();
    }

    // Asynchronous continuations: the signal is raised on the accept loop, which StopAsync awaits.
    private static TaskCompletionSource NewIpcFailedSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        // VELO-56: the current NIC selection travels with the inventory so the GUI can show
        // and edit it without a second round-trip (null is never needed here — this host
        // always reports a selection; null only occurs against older services).
        return new IpcNicListResult { Nics = nics, Selection = _selection.Describe(SelectionInventoryBindings()) };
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
        IsWireless = info.Descriptor.InterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211,
        IsExplicitlySelectable = info.IsExplicitlySelectable,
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

    // ---- NIC selection (VELO-56, INicSelectionControl) ------------------------------------

    /// <summary>The current selection projected against the latest inventory (thread-safe).</summary>
    public IpcNicSelection GetSelection() => _selection.Describe(SelectionInventoryBindings());

    private NicSet SelectionInventoryBindings()
        => _selection.Mode == IpcNicSelectionMode.Explicit
            ? _monitor.CurrentSelectableBindings
            : _monitor.CurrentBindings;

    /// <summary>
    /// Applies a new NIC selection and rebuilds the engine session so <b>new</b> connections
    /// use it (established connections are never migrated). Names are validated against the
    /// current candidate inventory — case-insensitively, like the CLI's <c>--nic-exact</c> —
    /// and stored in the inventory's canonical spelling; a request naming a non-candidate
    /// (excluded/virtual/unknown) adapter changes nothing and is rejected. The rebuild runs
    /// through the proxy gate, so it is serialised with refresh-loop rebuilds and the local
    /// proxy resumes on the same port.
    /// </summary>
    public async Task<IpcNicSelection> SelectAsync(IpcNicSelectParams parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        Action applySelection;
        IReadOnlyList<string>? requested = parameters.NicNames;
        if (requested is null || requested.Count == 0)
        {
            applySelection = _selection.SetAuto;
            _logger.LogInformation("NIC selection set to automatic (every candidate NIC is usable for new connections)");
        }
        else
        {
            IReadOnlyList<AdapterInfo> candidates = _monitor.GetAll()
                .Where(a => a.IsExplicitlySelectable)
                .ToList();
            var canonical = new List<string>(requested.Count);
            var unknown = new List<string>();
            foreach (string name in requested)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new NicSelectionRejectedException("NIC names must not be empty.");

                AdapterInfo? match = null;
                foreach (AdapterInfo candidate in candidates)
                {
                    if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        match = candidate;
                        break;
                    }
                }

                if (match is null)
                {
                    unknown.Add(name.Trim());
                }
                else if (!canonical.Contains(match.Name, StringComparer.OrdinalIgnoreCase))
                {
                    canonical.Add(match.Name); // dedupe, keep the inventory's spelling and order
                }
            }

            if (unknown.Count > 0)
            {
                throw new NicSelectionRejectedException(
                    $"Not a current selectable physical NIC: {string.Join(", ", unknown)}. " +
                    "Virtual/VPN adapters and unavailable Wi-Fi stay excluded.");
            }

            applySelection = () => _selection.SetExplicit(canonical);
            _logger.LogInformation("NIC selection set to explicit: {Names}", string.Join(", ", canonical));
        }

        await ApplyEffectiveInventoryAsync(applySelection).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return GetSelection();
    }

    // Accessed only inside the proxy gate, along with every engine update.
    private NicSet _appliedInventory = NicSet.Empty;

    private Task ApplyEffectiveInventoryAsync(Action? applySelection = null) => _proxy.RunConditionalEngineRebuildAsync(() =>
    {
        applySelection?.Invoke();
        // Resolve selection inside the gate so a concurrent refresh cannot restore a stale
        // Wi-Fi selection (VELO-56/89). Speed-only changes leave the proxy listener live.
        NicSet effective = _selection.Apply(SelectionInventoryBindings()).WithLastKnownSpeeds(_appliedInventory);
        var (engine, bindings) = _engineSession.Current;
        if (NicSet.SameBindings(bindings, effective.Bindings))
        {
            if (engine is not null && !_appliedInventory.SameSpeeds(effective))
            {
                engine.UpdateLinkSpeeds(effective.LinkSpeeds);
                _logger.LogInformation("NIC link speed changed for the active selection ({Mode})", _selection.Mode);
            }
            _appliedInventory = effective;
            return null;
        }

        // Topology changes stop the proxy before replacing the engine (VELO-31).
        // Rebuild carries forward cumulative statistics across generations (VELO-60).
        return () =>
        {
            _engineSession.Rebuild(effective.Bindings, effective.LinkSpeeds);
            _appliedInventory = effective;
        };
    });
}
