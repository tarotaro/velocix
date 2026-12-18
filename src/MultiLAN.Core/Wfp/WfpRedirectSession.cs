namespace MultiLAN.Core.Wfp;

public enum WfpRedirectSessionState
{
    /// <summary>
    /// Teardown confirmed: no filters installed, ordinary Windows networking. A fail-open state.
    /// </summary>
    Stopped,

    /// <summary>Filters installed and the policy is live.</summary>
    Active,

    /// <summary>
    /// An arm attempt failed and the engine was torn down cleanly, so no filters are installed
    /// (a fail-open state). A later <see cref="WfpRedirectSession.Start"/> may retry.
    /// </summary>
    Faulted,

    /// <summary>
    /// Teardown FAILED: the engine threw while removing filters, so filters <b>may still be installed</b>
    /// and traffic may still be redirected. This is explicitly NOT a fail-open state — it is a degraded
    /// state that must be retried (call <see cref="WfpRedirectSession.Stop"/> again) or escalated.
    /// </summary>
    StopFailed,
}

/// <summary>
/// Raised by <see cref="WfpRedirectSession.Stop"/> when the engine fails to remove its filters. Teardown
/// is unconfirmed: the caller must retry <see cref="WfpRedirectSession.Stop"/> or escalate rather than
/// assume ordinary networking has been restored.
/// </summary>
public sealed class WfpRedirectStopException : Exception
{
    public WfpRedirectStopException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>
/// Owns the lifecycle of the WFP redirect over an <see cref="IWfpRedirectEngine"/>: arm on start,
/// tear down on stop.
/// </summary>
/// <remarks>
/// <para>
/// Pure, cross-platform orchestration (the engine is injected), so the lifecycle guarantees are unit
/// tested on macOS/Linux. It installs nothing itself. The fail-open guarantee is state-specific, not
/// "anything that is not <see cref="WfpRedirectSessionState.Active"/>": only
/// <see cref="WfpRedirectSessionState.Stopped"/> and <see cref="WfpRedirectSessionState.Faulted"/>
/// guarantee no filters are installed. <see cref="WfpRedirectSessionState.StopFailed"/> means teardown
/// threw and filters may still be in place — <see cref="IsFailOpen"/> reports this honestly rather than
/// claiming ordinary routing was restored (ADR 0012).
/// </para>
/// <para>
/// A failed or throwing arm still tears the engine down; it only reaches
/// <see cref="WfpRedirectSessionState.Faulted"/> when that teardown also succeeds, otherwise it reports
/// <see cref="WfpRedirectSessionState.StopFailed"/>.
/// </para>
/// </remarks>
public sealed class WfpRedirectSession : IDisposable
{
    private readonly IWfpRedirectEngine _engine;
    private readonly object _gate = new();
    private bool _disposed;

    public WfpRedirectSession(IWfpRedirectEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public WfpRedirectSessionState State { get; private set; } = WfpRedirectSessionState.Stopped;

    /// <summary>Short machine-readable reason for the last fault/teardown failure (never a payload).</summary>
    public string? LastError { get; private set; }

    /// <summary>True only while filters are installed and traffic may be redirected.</summary>
    public bool IsActive => State == WfpRedirectSessionState.Active;

    /// <summary>
    /// True only when it is proven that no filters are installed and ordinary Windows networking is in
    /// effect (<see cref="WfpRedirectSessionState.Stopped"/> or <see cref="WfpRedirectSessionState.Faulted"/>).
    /// False for <see cref="WfpRedirectSessionState.Active"/> and for
    /// <see cref="WfpRedirectSessionState.StopFailed"/>, where teardown is unconfirmed.
    /// </summary>
    public bool IsFailOpen => State is WfpRedirectSessionState.Stopped or WfpRedirectSessionState.Faulted;

    /// <summary>
    /// Arms the redirect. Idempotent while already active, and retriable from
    /// <see cref="WfpRedirectSessionState.Stopped"/> or <see cref="WfpRedirectSessionState.Faulted"/>
    /// (both prove no filters are installed). It is <b>rejected</b> from
    /// <see cref="WfpRedirectSessionState.StopFailed"/> with <see cref="InvalidOperationException"/>:
    /// a prior teardown did not complete, so filters may still be installed and re-arming over them
    /// could stack filters or act on inconsistent engine state. Call <see cref="Stop"/> until it returns
    /// (back to <see cref="WfpRedirectSessionState.Stopped"/>) to re-synchronise before starting again.
    /// On an engine failure the session tears the engine down: it ends in
    /// <see cref="WfpRedirectSessionState.Faulted"/> (fail open) when teardown succeeds, or
    /// <see cref="WfpRedirectSessionState.StopFailed"/> when teardown also fails (filters may remain). The
    /// returned result carries the reason. Never throws for an expected "cannot arm" condition.
    /// </summary>
    public WfpEngineStartResult Start(WfpEngineStartContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State == WfpRedirectSessionState.Active) return WfpEngineStartResult.Success();
            if (State == WfpRedirectSessionState.StopFailed)
                throw new InvalidOperationException(
                    "Cannot re-arm the WFP redirect from StopFailed: a prior teardown did not complete and " +
                    "filters may still be installed. Call Stop() until it returns (Stopped) before starting again.");

            WfpEngineStartResult result;
            try
            {
                result = _engine.Start(context);
            }
            catch (Exception ex)
            {
                // An engine that threw may have installed partial state; tear it down to fail open.
                return FailStart($"engine-threw:{ex.GetType().Name}");
            }

            if (result.Armed)
            {
                State = WfpRedirectSessionState.Active;
                LastError = null;
                return result;
            }

            return FailStart(result.FailureReason ?? "engine-start-failed", result);
        }
    }

    // Tears the engine down after a failed arm. Faulted (fail open) only when teardown succeeds;
    // StopFailed when it does not, so we never claim fail open while filters may remain.
    private WfpEngineStartResult FailStart(string reason, WfpEngineStartResult? original = null)
    {
        if (TryStopEngine(out string? stopError))
        {
            State = WfpRedirectSessionState.Faulted;
            LastError = reason;
            return original ?? WfpEngineStartResult.Failure(reason);
        }

        State = WfpRedirectSessionState.StopFailed;
        LastError = $"{reason};teardown-failed:{stopError}";
        return WfpEngineStartResult.Failure(LastError);
    }

    /// <summary>
    /// Tears the redirect down. Safe to call anytime and idempotent. On success the session is
    /// <see cref="WfpRedirectSessionState.Stopped"/> (fail open). If the engine throws, the session
    /// becomes <see cref="WfpRedirectSessionState.StopFailed"/> — filters may still be installed — and a
    /// <see cref="WfpRedirectStopException"/> is thrown so the caller cannot mistake an unconfirmed
    /// teardown for restored routing; a later <see cref="Stop"/> call retries.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;

            if (TryStopEngine(out string? stopError))
            {
                State = WfpRedirectSessionState.Stopped;
                LastError = null;
                return;
            }

            State = WfpRedirectSessionState.StopFailed;
            LastError = $"teardown-failed:{stopError}";
            throw new WfpRedirectStopException(
                "WFP redirect teardown failed; filters may still be installed. Retry Stop() or escalate.",
                _lastStopException!);
        }
    }

    private Exception? _lastStopException;

    // Attempts engine teardown without propagating. Returns true on success; on failure returns false
    // and surfaces a short reason plus the captured exception (for Stop() to wrap).
    private bool TryStopEngine(out string? error)
    {
        try
        {
            _engine.Stop();
            _lastStopException = null;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            _lastStopException = ex;
            error = ex.GetType().Name;
            return false;
        }
    }

    /// <summary>
    /// Best-effort teardown that never throws (IDisposable contract). If the engine throws, the session
    /// is left in <see cref="WfpRedirectSessionState.StopFailed"/> with <see cref="LastError"/> set, so a
    /// failed teardown is still observable rather than silently reported as stopped.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            if (TryStopEngine(out string? stopError))
            {
                State = WfpRedirectSessionState.Stopped;
                LastError = null;
            }
            else
            {
                State = WfpRedirectSessionState.StopFailed;
                LastError = $"teardown-failed:{stopError}";
            }
        }
    }
}
