namespace MultiLAN.Presentation.Services;

/// <summary>
/// The default <see cref="IServiceConnection"/> used at runtime until the Windows service
/// (Phase 4) exists. Always reports <see cref="ServiceAvailability.Unavailable"/> and never
/// raises updates, so the dashboard shows an explicit unavailable state and never claims
/// measured bandwidth.
/// </summary>
public sealed class UnavailableServiceConnection : IServiceConnection
{
    private readonly ServiceSnapshot _snapshot;

    public UnavailableServiceConnection(string? detail = null)
        => _snapshot = ServiceSnapshot.Unavailable(detail);

    public ServiceSnapshot Current => _snapshot;

    public event EventHandler<ServiceSnapshot>? SnapshotChanged
    {
        add { /* never raises: no live service */ }
        remove { }
    }
}
