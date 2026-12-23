namespace MultiLAN.Core.Detection;

/// <summary>
/// Production <see cref="IPowerResumeSignal"/> backed by the OS power-notification
/// mechanisms (VELO-69, docs/adr/0016): on Windows a hidden message-only window on a
/// dedicated pump thread, registered for the user-mode suspend/resume notification
/// family (<c>RegisterSuspendResumeNotification</c>) and for power-setting changes
/// (<c>RegisterPowerSettingNotification</c>) — both without admin rights, drivers or
/// Windows setting changes. On other platforms no source is wired: the class compiles
/// and runs everywhere, <see cref="Resumed"/> simply never fires, and consumers keep
/// their periodic re-detection fallback (the service host does) — the same honest
/// boundary <see cref="SystemNicChangeSignal"/> documents.
///
/// Which notifications surface as <see cref="Resumed"/>: every resume-family event
/// (<see cref="PowerBroadcastKind.ResumeAutomatic"/> — the message the OS documentation
/// guarantees on every resume — plus <see cref="PowerBroadcastKind.ResumeSuspend"/>,
/// <see cref="PowerBroadcastKind.ResumeCritical"/> and
/// <see cref="PowerBroadcastKind.PowerSettingChanged"/>). A
/// <see cref="PowerBroadcastKind.Suspending"/> notice is counted for diagnostics but
/// never raised: there is nothing to re-detect before the machine goes down.
///
/// The platform source is wired in the constructor and released by <see cref="Dispose"/>
/// (idempotent). The attach/detach mechanism is an injectable seam so tests drive
/// synthetic notifications deterministically and never wait for real OS power events.
/// Consumer exceptions are contained (a faulty consumer must not crash the OS event
/// path or the service; the periodic re-detection fallback keeps working regardless).
///
/// VELO-74: also implements <see cref="IPowerResumeSignalDiagnostics"/> so the service
/// host can report the platform source's registration outcome in the startup log —
/// the diagnostic <see cref="WindowsPowerNotificationSource"/> has always recorded but
/// nobody consumed (runbook 付録E.2 finding F1).
/// </summary>
public sealed class SystemPowerResumeSignal : IPowerResumeSignal, IPowerResumeSignalDiagnostics, IDisposable
{
    private readonly WindowsPowerNotificationSource? _nativeSource;
    private readonly Action<Action<PowerBroadcastKind>> _attach;
    private readonly Action _detach;
    private readonly object _lock = new();
    private bool _disposed;

    /// <inheritdoc/>
    public event EventHandler? Resumed;

    /// <summary>
    /// Wires the platform power source for the object's whole lifetime: the Windows
    /// notification source when running on Windows, a no-op elsewhere (the signal then
    /// never fires — periodic re-detection remains the fallback by design).
    /// </summary>
    public SystemPowerResumeSignal()
        : this(null, null)
    {
    }

    /// <param name="attachSource">
    /// Subscription mechanism seam: wires <paramref name="handler"/> (called with each
    /// observed <see cref="PowerBroadcastKind"/>). Null (with
    /// <paramref name="detachSource"/> also null) = the platform default source.
    /// Tests inject a synthetic source so they can raise notifications deterministically.
    /// </param>
    /// <param name="detachSource">
    /// Unsubscription mechanism seam; releases whatever <paramref name="attachSource"/>
    /// wired. Must be provided together with <paramref name="attachSource"/> (or both
    /// null for the platform default).
    /// </param>
    /// <exception cref="ArgumentException">Exactly one of the two seams is null.</exception>
    public SystemPowerResumeSignal(
        Action<Action<PowerBroadcastKind>>? attachSource,
        Action? detachSource)
    {
        if ((attachSource is null) != (detachSource is null))
            throw new ArgumentException(
                "attachSource and detachSource must be provided together (or both null for the platform default source).",
                attachSource is null ? nameof(detachSource) : nameof(attachSource));

        if (attachSource is null)
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows: the real OS power-notification source (hidden window + pump
                // thread + user-mode registrations). Created here, released by Dispose.
                _nativeSource = new WindowsPowerNotificationSource();
                _attach = _nativeSource.Attach;
                _detach = _nativeSource.Detach;
            }
            else
            {
                // Non-Windows: no power source exists in this abstraction. The signal is
                // still valid and disposable; it simply never raises (docs/adr/0016).
                _nativeSource = null;
                _attach = _ => { };
                _detach = () => { };
            }
        }
        else
        {
            _nativeSource = null;
            _attach = attachSource;
            _detach = detachSource!;
        }

        _attach(OnSourceNotification);
    }

    /// <summary>
    /// Wires the given platform source (VELO-90): the production wiring with a fake native
    /// API, so registration failures are testable on any OS.
    /// </summary>
    internal SystemPowerResumeSignal(WindowsPowerNotificationSource nativeSource)
    {
        ArgumentNullException.ThrowIfNull(nativeSource);
        _nativeSource = nativeSource;
        _attach = nativeSource.Attach;
        _detach = nativeSource.Detach;
        _attach(OnSourceNotification);
    }

    /// <summary>Number of times the source raised any notification (diagnostics/tests).</summary>
    public int OsNotificationCount { get; private set; }

    /// <summary>
    /// <see cref="IPowerResumeSignalDiagnostics.HasPlatformSource"/>: true only for the
    /// real Windows source wired by the default constructor — never with an injected
    /// test seam and never on non-Windows (where no source exists by design).
    /// </summary>
    public bool HasPlatformSource => _nativeSource is not null;

    /// <summary>
    /// <see cref="IPowerResumeSignalDiagnostics.PlatformSourceFailure"/>: the platform
    /// source's own diagnostic (null = attached cleanly, or no platform source). The
    /// constructor's <c>Attach</c> is bounded (5 s) and the source records registration
    /// failures before reporting ready, so this reflects the registration outcome right
    /// after construction; a later pump failure can only appear in subsequent reads.
    /// </summary>
    public string? PlatformSourceFailure => _nativeSource?.Failure;

    /// <summary>
    /// <see cref="IPowerResumeSignalDiagnostics.RegistrationResults"/>: the platform source's
    /// per-API outcomes; empty without a platform source.
    /// </summary>
    public IReadOnlyList<PowerNotificationRegistrationResult> RegistrationResults
        => _nativeSource?.RegistrationResults ?? [];

    private void OnSourceNotification(PowerBroadcastKind kind)
    {
        OsNotificationCount++;
        if (kind == PowerBroadcastKind.Suspending)
            return; // Observed but not surfaced: nothing to re-detect before suspend.

        try
        {
            // A faulty consumer must not crash the OS event path or the service: the
            // periodic re-detection fallback keeps working regardless.
            Resumed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // Swallowed by design (notification-only seam; consumers log their own failures).
        }
    }

    /// <summary>Releases the platform source; idempotent and safe from any thread.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try { _detach(); }
            catch (Exception) { /* best-effort release; the process is tearing down */ }
            Resumed = null; // drop consumer references (allowed inside the declaring class)
        }
    }
}
