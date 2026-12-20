namespace MultiLAN.Core.Detection;

/// <summary>
/// "The network changed — re-detect now" notification seam (VELO-60, docs/adr/0015).
///
/// The signal is <b>notification-only and carries no state</b>: raising it means "some
/// adapter, link or address situation changed somewhere", never "here is what changed".
/// Consumers react by re-running detection against the OS and applying the fresh result
/// through their existing observation path. That indirection is what makes the notification
/// stream safe to consume:
/// <list type="bullet">
/// <item><b>Duplicates and bursts</b> collapse into one re-detection (the observed
/// inventory is idempotent — re-applying identical facts changes nothing).</item>
/// <item><b>Order inversions and stale notifications</b> are harmless: the source of
/// truth is always the fresh detection result, never a notification payload.</item>
/// <item><b>Link flaps</b> are damped downstream by the health tracker's cooldowns,
/// exactly as for periodic observations.</item>
/// </list>
///
/// A missing notification is never an "all clear": consumers must keep a periodic
/// re-detection fallback, because OS event sources can coalesce, drop or (on some
/// adapters) miss changes. Producers may raise <see cref="Changed"/> from any thread;
/// handlers must be quick, must not throw, and must treat the signal as a trigger only.
/// Implementations stay behind this abstraction so tests drive synthetic signals and
/// never depend on OS events (docs/adr/0008/0015).
/// </summary>
public interface INicChangeSignal
{
    /// <summary>
    /// Raised when the OS reports <em>some</em> network change (adapter added/removed,
    /// link state or address changed). The arguments carry no NIC information by design —
    /// re-detect to learn what changed.
    /// </summary>
    event EventHandler? Changed;
}
