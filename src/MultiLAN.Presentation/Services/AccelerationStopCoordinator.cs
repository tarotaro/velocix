using MultiLAN.Core.Net.Proxy.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>What the service side did during a stop-only acceleration stop (VELO-291).</summary>
public enum AccelerationStopServiceOutcome
{
    /// <summary>The service accepted the stop (the stop is idempotent — an already-stopped proxy counts too).</summary>
    Stopped,

    /// <summary>
    /// There was no connected service that supports proxy control, so no service-side stop was
    /// sent. This is not a failure: the Windows proxy restore is still attempted.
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
/// - The service stop is sent only when the snapshot says the service is connected and supports
///   proxy control — the same gate as the dashboard's proxy toggle. When connected, the stop is
///   sent even if the snapshot reports the proxy already stopped: the service-side stop is
///   idempotent and the snapshot may be stale while the listener is actually up.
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
    private int _stopInProgress;

    /// <param name="snapshot">
    /// The current service snapshot (e.g. <c>service.Current</c>). Null or a non-connected
    /// snapshot means "no service to stop" — the restore still runs.
    /// </param>
    /// <param name="proxyControl">The service connection's proxy-control surface (stop-only use here).</param>
    /// <param name="systemProxy">The WinINET restore surface; non-throwing by contract.</param>
    public AccelerationStopCoordinator(
        Func<ServiceSnapshot?> snapshot,
        IProxyControlConnection proxyControl,
        ISystemProxyControl systemProxy)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _proxyControl = proxyControl ?? throw new ArgumentNullException(nameof(proxyControl));
        _systemProxy = systemProxy ?? throw new ArgumentNullException(nameof(systemProxy));
    }

    /// <summary>
    /// Stops acceleration: the service-side stop (when the connected service can honour it),
    /// followed by the Windows proxy restore (always). Never throws for service-side or WinINET
    /// problems — outcomes are returned; only caller cancellation propagates.
    /// </summary>
    public async Task<AccelerationStopResult> StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _stopInProgress, 1, 0) != 0)
            return AccelerationStopResult.Duplicate();

        try
        {
            AccelerationStopServiceOutcome serviceStop = AccelerationStopServiceOutcome.Skipped;
            string? error = null;

            ServiceSnapshot? snapshot = _snapshot();
            if (snapshot is { Availability: ServiceAvailability.Connected, ProxyControlSupported: true })
            {
                // Sent unconditionally while connected: the command is idempotent and the
                // snapshot may be stale (the listener may actually be up).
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
        }
        finally
        {
            Interlocked.Exchange(ref _stopInProgress, 0);
        }
    }
}