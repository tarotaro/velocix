using MultiLAN.Core.Net.Proxy.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>What the service side did during a stop-only acceleration stop (VELO-291).</summary>
public enum AccelerationStopServiceOutcome
{
    /// <summary>The service accepted the stop (the stop is idempotent — an already-stopped proxy counts too).</summary>
    Stopped,

    /// <summary>
    /// The connected service explicitly reports that it does not support proxy control, so no
    /// service-side stop was sent (VELO-291 review point ①). This is not a failure: the Windows
    /// proxy restore is still attempted. Every other snapshot state — unknown, connecting,
    /// unavailable, error, or connected-and-supported — attempts the stop.
    /// </summary>
    Skipped,

    /// <summary>The service answered with a failure; the loopback proxy may still be listening.</summary>
    Failed,
}

/// <summary>
/// The outcome of one tray "stop acceleration" run (VELO-291): the service-side stop result and
/// the Windows (WinINET) restore result, plus the reason to show when the run did not succeed.
/// </summary>
/// <param name="ServiceStop">What the service side did (see <see cref="AccelerationStopServiceOutcome"/>).</param>
/// <param name="Restore">The WinINET restore outcome (always attempted, so always present).</param>
/// <param name="Error">
/// The failure reason to surface: the service's reason when the stop failed, otherwise the
/// restore's message when the restore did not succeed. Null on success and for duplicates.
/// </param>
/// <param name="AlreadyRunning">True when a stop was already in progress and this request was a no-op.</param>
public sealed record AccelerationStopResult(
    AccelerationStopServiceOutcome ServiceStop,
    SystemProxyRestoreOutcome Restore,
    string? Error,
    bool AlreadyRunning = false)
{
    /// <summary>
    /// True when the stop completed as far as this run could: the service side stopped (or had
    /// nothing to stop) AND the Windows proxy restore verifiably succeeded (or had nothing to
    /// restore). A duplicate click is never "succeeded" — the run it duplicates decides.
    /// </summary>
    public bool Succeeded => !AlreadyRunning
        && ServiceStop != AccelerationStopServiceOutcome.Failed
        && Restore is SystemProxyRestoreOutcome.Restored or SystemProxyRestoreOutcome.NothingToRestore;

    /// <summary>A stop was already in progress; this request did nothing (neither success nor failure).</summary>
    public static AccelerationStopResult Duplicate() =>
        new(AccelerationStopServiceOutcome.Skipped, SystemProxyRestoreOutcome.NothingToRestore, null, true);
}

/// <summary>
/// Stop-only coordinator behind the tray's "高速化を停止" item (VELO-291): it stops the
/// service-hosted loopback proxy through the existing <see cref="IProxyControlConnection.StopProxyAsync"/>
/// path and then restores the user's Windows (WinINET) proxy configuration — the same two steps
/// the dashboard performs, without opening the main window and without ever starting anything.
///
/// Stop-only by construction: this class never calls <see cref="IProxyControlConnection.StartProxyAsync"/>,
/// which requires explicit user consent. A stale snapshot can therefore never turn a stop into a start.
///
/// Honesty rules (mirroring the dashboard and the WinINET state machine):
/// - The service stop is sent for EVERY snapshot state except "connected and explicitly
///   without proxy control" (VELO-291 review point ①): an unknown, stale, or mid-connect
///   snapshot must never silently skip the emergency stop. The stop is idempotent (an
///   already-stopped proxy counts too), so it is safe while connected even if the snapshot
///   reports the proxy already stopped; a service that cannot honour it answers with a failure
///   result, surfaced as "stop unconfirmed" rather than hidden.
/// - The stop runs serialized through the shared <see cref="ProxyControlGate"/> (VELO-291
///   review P2-2): a dashboard proxy toggle in flight finishes first, so a start and this stop
///   can never interleave — an emergency stop during a start is applied afterwards.
/// - The WinINET restore is ALWAYS attempted, even when the service is not connected or the stop
///   failed, so the browser is never left pointing at a dead endpoint.
/// - Success is reported only when neither side failed; a restore that could not complete
///   (Unavailable / VerifyFailed / Failed) is never presented as success.
/// - A second click while a stop is in flight is a no-op (<see cref="AccelerationStopResult.AlreadyRunning"/>),
///   so rapid clicks issue at most one stop command and one restore per run.
/// </summary>
public sealed class AccelerationStopCoordinator
{
    private readonly Func<ServiceSnapshot?> _snapshot;
    private readonly IProxyControlConnection _proxyControl;
    private readonly ISystemProxyControl _systemProxy;
    private readonly ProxyControlGate _gate;
    private int _stopInProgress;

    /// <param name="snapshot">
    /// The current service snapshot (e.g. <c>service.Current</c>), read inside the gate so it
    /// is as fresh as this run can get. A null / non-connected snapshot no longer skips the
    /// stop: the stop is attempted anyway (only "connected without proxy control" skips it).
    /// </param>
    /// <param name="proxyControl">The service connection's proxy-control surface (stop-only use here).</param>
    /// <param name="systemProxy">The WinINET restore surface; non-throwing by contract.</param>
    /// <param name="gate">
    /// The shared GUI proxy-control gate (VELO-291 review P2-2) serializing this stop against
    /// the dashboard's proxy toggle. Null = a private gate (nothing else to serialize against).
    /// </param>
    public AccelerationStopCoordinator(
        Func<ServiceSnapshot?> snapshot,
        IProxyControlConnection proxyControl,
        ISystemProxyControl systemProxy,
        ProxyControlGate? gate = null)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _proxyControl = proxyControl ?? throw new ArgumentNullException(nameof(proxyControl));
        _systemProxy = systemProxy ?? throw new ArgumentNullException(nameof(systemProxy));
        _gate = gate ?? new ProxyControlGate();
    }

    /// <summary>
    /// Stops acceleration: the service-side stop (attempted for every snapshot state except
    /// "connected and explicitly without proxy control"), followed by the Windows proxy restore
    /// (always). The whole run is serialized through the shared <see cref="ProxyControlGate"/>,
    /// so a dashboard proxy toggle in flight finishes before this stop touches the service, and
    /// the stop is announced on the gate's stop mark before queueing (VELO-291 review P2,
    /// round 2), so a browser-acceleration apply waiting on the gate skips itself instead of
    /// re-pointing the browsers at the listener this stop takes down.
    /// Never throws for service-side or WinINET problems — outcomes are returned; only caller
    /// cancellation propagates.
    /// </summary>
    public async Task<AccelerationStopResult> StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _stopInProgress, 1, 0) != 0)
            return AccelerationStopResult.Duplicate();

        try
        {
            // VELO-291 review P2 (round 2): announce the stop BEFORE queueing on the gate. A
            // browser-acceleration apply already waiting on the gate compares this mark when it
            // acquires the gate and skips itself, so a stop clicked while an apply is pending
            // can never leave the browsers pointed at the listener this stop takes down.
            _gate.BeginStop();

            // VELO-291 review P2-2: serialized against the dashboard's proxy toggle through the
            // shared gate. The snapshot is read INSIDE the gate so it is as fresh as this run
            // can get, and neither the stop IPC nor the WinINET restore can interleave with a
            // dashboard start/stop that is still in flight.
            return await _gate.RunAsync(async () =>
            {
                AccelerationStopServiceOutcome serviceStop = AccelerationStopServiceOutcome.Skipped;
                string? error = null;

                ServiceSnapshot? snapshot = _snapshot();

                // VELO-291 review point ①: the stop is attempted for EVERY state except a
                // connected service that explicitly lacks proxy control. An unknown / stale /
                // connecting snapshot must not silently skip the emergency stop: the service
                // answers a stop for a dead or already-stopped listener with an idempotent
                // result, and a real failure comes back as a failure result surfaced below as
                // "stop unconfirmed" (the WinINET restore still runs regardless).
                if (snapshot is not { Availability: ServiceAvailability.Connected, ProxyControlSupported: false })
                {
                    ProxyCommandResult stop = await _proxyControl.StopProxyAsync(cancellationToken).ConfigureAwait(false);
                    if (stop.Success)
                    {
                        serviceStop = AccelerationStopServiceOutcome.Stopped;
                    }
                    else
                    {
                        serviceStop = AccelerationStopServiceOutcome.Failed;
                        error = stop.Error;
                    }
                }

                // Always attempted — even when the service is down or the stop failed — so the
                // browser is never left pointed at the loopback endpoint. Non-throwing by contract.
                SystemProxyRestoreResult restore = _systemProxy.Disable();
                if (!restore.Succeeded && error is null)
                    error = restore.Message;

                return new AccelerationStopResult(serviceStop, restore.Outcome, error);
            });
        }
        finally
        {
            Interlocked.Exchange(ref _stopInProgress, 0);
        }
    }
}