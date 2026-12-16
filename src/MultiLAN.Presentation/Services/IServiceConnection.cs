namespace MultiLAN.Presentation.Services;

/// <summary>
/// Abstraction over the (future, Phase 4) Windows service that will own the live connection
/// engine. The dashboard binds to this instead of to the engine directly, so the GUI works
/// today against an <see cref="UnavailableServiceConnection"/> and a
/// <see cref="MockServiceConnection"/>, and later against a real IPC-backed implementation
/// without view-model changes.
/// </summary>
public interface IServiceConnection
{
    /// <summary>The most recent snapshot (never null; defaults to an Unavailable snapshot).</summary>
    ServiceSnapshot Current { get; }

    /// <summary>Raised whenever <see cref="Current"/> is replaced with a newer snapshot.</summary>
    event EventHandler<ServiceSnapshot>? SnapshotChanged;
}
