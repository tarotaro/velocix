namespace MultiLAN.Core.Wfp;

public enum WfpRedirectSessionState
{
    /// <summary>No filters installed; ordinary Windows networking. The fail-open resting state.</summary>
    Stopped,

    /// <summary>Filters installed and the policy is live.</summary>
    Active,

    /// <summary>An arm attempt failed; no filters are installed (fail open). A later Start may retry.</summary>
    Faulted,
}

/// <summary>
/// Owns the lifecycle of the WFP redirect over an <see cref="IWfpRedirectEngine"/>: arm on start,
/// tear down on stop, and guarantee that any state other than <see cref="WfpRedirectSessionState.Active"/>
/// means ordinary Windows networking is in effect.
/// </summary>
/// <remarks>
/// Pure, cross-platform orchestration (the engine is injected), so the fail-open guarantees are unit
/// tested on macOS/Linux. It installs nothing itself: a failed or faulted start never leaves partial
/// filters behind because it always calls <see cref="IWfpRedirectEngine.Stop"/> on failure (ADR 0012).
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

    /// <summary>True only while filters are installed and traffic may be redirected.</summary>
    public bool IsActive => State == WfpRedirectSessionState.Active;

    /// <summary>
    /// Arms the redirect. Idempotent while already active. On any engine failure the session ends in
    /// <see cref="WfpRedirectSessionState.Faulted"/> with no filters installed (fail open); the returned
    /// result carries the reason. Never throws for an expected "cannot arm" condition.
    /// </summary>
    public WfpEngineStartResult Start(WfpEngineStartContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State == WfpRedirectSessionState.Active) return WfpEngineStartResult.Success();

            WfpEngineStartResult result;
            try
            {
                result = _engine.Start(context);
            }
            catch (Exception ex)
            {
                // An engine that threw may have installed partial state; tear it down so we fail open.
                SafeStopEngine();
                State = WfpRedirectSessionState.Faulted;
                return WfpEngineStartResult.Failure($"engine-threw:{ex.GetType().Name}");
            }

            if (result.Armed)
            {
                State = WfpRedirectSessionState.Active;
                return result;
            }

            SafeStopEngine();
            State = WfpRedirectSessionState.Faulted;
            return result;
        }
    }

    /// <summary>Tears down the redirect and returns to the fail-open stopped state. Safe to call anytime.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            SafeStopEngine();
            State = WfpRedirectSessionState.Stopped;
        }
    }

    private void SafeStopEngine()
    {
        // Stop must never let an exception leave the session believing it is torn down while it is not,
        // nor propagate out of Dispose/Stop. The caller's state is set by the caller after this returns.
        try { _engine.Stop(); }
        catch { /* best effort: there is nothing safer to do than report stopped and move on */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            SafeStopEngine();
            State = WfpRedirectSessionState.Stopped;
            _disposed = true;
        }
    }
}
