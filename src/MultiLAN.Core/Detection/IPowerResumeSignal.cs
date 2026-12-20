namespace MultiLAN.Core.Detection;

/// <summary>
/// "The machine's power state just changed — re-detect now" notification seam
/// (VELO-69, docs/adr/0016). The companion of <see cref="INicChangeSignal"/>
/// (VELO-60, docs/adr/0015) for the one network-relevant power transition that
/// <see cref="INicChangeSignal"/> does not reliably cover: suspend/resume.
///
/// Like the NIC change signal this is <b>notification-only and carries no state</b>:
/// raising it means "the system resumed from a low-power state (or a related power
/// setting changed)", never "here is what changed". After a resume the adapter
/// situation is whatever the OS says it is now — links may have re-negotiated,
/// addresses may have been re-assigned, a docking/undocking event may have added or
/// removed adapters — so consumers react by re-running detection against the OS and
/// applying the fresh result through their existing observation path. That
/// indirection is what makes the notification stream safe to consume:
/// <list type="bullet">
/// <item><b>Duplicates and bursts</b> collapse into one re-detection (a single resume
/// typically raises several notifications — the observed inventory is idempotent).</item>
/// <item><b>Stale notifications</b> are harmless: the source of truth is always the
/// fresh detection result, never a notification payload.</item>
/// <item><b>Link flaps</b> around the resume are damped downstream by the health
/// tracker's cooldowns, exactly as for periodic observations.</item>
/// </list>
///
/// A missing notification is never an "all clear": consumers must keep a periodic
/// re-detection fallback, because OS power event sources can coalesce or miss
/// transitions (and the platform APIs behind different implementations are not
/// guaranteed lossless). Producers may raise <see cref="Resumed"/> from any thread;
/// handlers must be quick, must not throw, and must treat the signal as a trigger
/// only. Implementations stay behind this abstraction so tests drive synthetic
/// signals and never depend on OS power events (docs/adr/0008/0015/0016).
/// </summary>
public interface IPowerResumeSignal
{
    /// <summary>
    /// Raised when the OS reports that the system resumed from a low-power state
    /// (or a registered power setting changed in a way that accompanies a resume).
    /// The arguments carry no power-state information by design — re-detect to learn
    /// what the resume changed.
    /// </summary>
    event EventHandler? Resumed;
}
