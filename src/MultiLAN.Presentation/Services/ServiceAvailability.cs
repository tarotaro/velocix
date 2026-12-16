namespace MultiLAN.Presentation.Services;

/// <summary>
/// Availability of the backing Windows service that will (Phase 4) own the live connection
/// engine. Until that service exists the GUI runs with an explicit
/// <see cref="Unavailable"/> state and never claims measured bandwidth success.
/// </summary>
public enum ServiceAvailability
{
    /// <summary>No service is connected (e.g. Phase 4 not implemented). Live stats are not available.</summary>
    Unavailable,

    /// <summary>A connection attempt to the service is in progress.</summary>
    Connecting,

    /// <summary>Connected to the service; snapshots carry live statistics.</summary>
    Connected,

    /// <summary>The service connection faulted; see the snapshot detail for the reason.</summary>
    Error,
}
