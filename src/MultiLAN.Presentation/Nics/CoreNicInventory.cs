using MultiLAN.Core.Detection;

namespace MultiLAN.Presentation.Nics;

/// <summary>
/// <see cref="INicInventory"/> backed by Core's <see cref="AdapterDiscovery"/>. Delegates all
/// detection and virtual/VPN filtering to Core and only projects the result into
/// <see cref="NicDisplay"/> rows — the GUI adds no NIC logic of its own.
/// </summary>
public sealed class CoreNicInventory : INicInventory
{
    private readonly AdapterDiscovery _discovery;

    /// <summary>Uses the live OS adapter source with default filter policy.</summary>
    public CoreNicInventory()
        : this(new AdapterDiscovery(new SystemNetworkAdapterSource()))
    {
    }

    public CoreNicInventory(AdapterDiscovery discovery)
        => _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));

    public IReadOnlyList<NicDisplay> GetAll()
        => _discovery.GetAll().Select(NicDisplay.FromAdapterInfo).ToList();

    public IReadOnlyList<NicDisplay> GetCandidates()
        => _discovery.GetCandidates().Select(NicDisplay.FromAdapterInfo).ToList();
}
