namespace MultiLAN.Core.Detection;

/// <summary>
/// Optional registration-diagnostics surface of an <see cref="IPowerResumeSignal"/>
/// implementation (VELO-74 — closes the observability gap VELO-72 recorded as finding
/// F1 in docs/ACCEPTANCE_RUNBOOK.md 付録E.2).
///
/// The notification seam itself stays "notification-only, no state" (docs/adr/0016
/// 決定 1): this interface carries no power-state information and is never part of the
/// notification path. It exists so a host can report — once, in the startup log —
/// whether the platform power-notification source could actually be wired.
/// <see cref="WindowsPowerNotificationSource"/> records every native failure (window
/// creation, either registration, the pump) in its <c>Failure</c> diagnostic and
/// degrades to "no source" without throwing (fail-safe by design, docs/adr/0016
/// 決定 2.4) — but nothing consumed that diagnostic, so the runbook §10.3 step 2
/// check "no failure recorded in the startup log" was vacuous: the log could not
/// distinguish "registration succeeded" from "nobody looked". The service host now
/// emits exactly one registration-result line at startup (succeeded / FAILED with
/// the reason / not wired on this platform), which makes that gate check real on a
/// real machine — and keeps the honest boundary: whether the OS ever delivers the
/// messages stays the §10 real-sleep verification, not this line.
///
/// Implementations: <see cref="SystemPowerResumeSignal"/> (production). Test fakes
/// implement it too, so the host's startup log is verifiable deterministically on
/// any OS (synthetic failure included — the native failure path itself only runs
/// on Windows).
/// </summary>
public interface IPowerResumeSignalDiagnostics
{
    /// <summary>
    /// true when a real OS power-notification source was wired (the Windows
    /// production source). false = no source exists in this process — a non-Windows
    /// platform or an injected synthetic/test source — so resume-triggered
    /// re-detection is inactive and the consumer's periodic re-detection remains
    /// the fallback by design (docs/adr/0016).
    /// </summary>
    bool HasPlatformSource { get; }

    /// <summary>
    /// Diagnostic describing why the platform source is not active; null = attached
    /// cleanly (or no failure was recorded yet). Reflects the state at the time of
    /// reading: registration failures are recorded during <c>Attach</c> — which the
    /// signal's constructor bounds to 5 s — so a line read right after construction
    /// reports the registration outcome; a later pump failure (e.g. the message loop
    /// stopping) can only show up in subsequent reads. Must never throw.
    /// </summary>
    string? PlatformSourceFailure { get; }

    /// <summary>
    /// Per-API registration outcomes in call order (VELO-90), so a host can log which native
    /// call failed and with which error code. Same read-time semantics as
    /// <see cref="PlatformSourceFailure"/>. Empty when there is no platform source or the
    /// implementation reports no detail. Must never throw.
    /// </summary>
    IReadOnlyList<PowerNotificationRegistrationResult> RegistrationResults => [];
}
