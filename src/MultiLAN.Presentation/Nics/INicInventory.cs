namespace MultiLAN.Presentation.Nics;

/// <summary>
/// Supplies NIC display rows to the dashboard. Backed at runtime by Core's adapter
/// discovery; backed in the designer/tests by a mock. Reading the local adapter inventory
/// does not need the (future) Windows service, so this is available even when the service is
/// unavailable.
/// </summary>
public interface INicInventory
{
    /// <summary>All adapters, classified (candidates and excluded), for the full NIC list.</summary>
    IReadOnlyList<NicDisplay> GetAll();

    /// <summary>Only the usable physical candidate NICs.</summary>
    IReadOnlyList<NicDisplay> GetCandidates();
}
