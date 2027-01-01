using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;

namespace MultiLAN.Presentation.Nics;

/// <summary>
/// <see cref="INicInventory"/> backed by Core's <see cref="AdapterDiscovery"/>. Delegates all
/// detection and virtual/VPN filtering to Core and only projects the result into
/// <see cref="NicDisplay"/> rows. The hardware facts it adds affect only the detected wired LAN
/// count, never which adapters are candidates.
/// </summary>
public sealed class CoreNicInventory : INicInventory
{
    private readonly AdapterDiscovery _discovery;
    private readonly Func<AdapterDescriptor, AdapterHardwareFacts> _readHardware;

    /// <summary>Uses the live OS adapter source with default filter policy.</summary>
    public CoreNicInventory()
        : this(new AdapterDiscovery(new SystemNetworkAdapterSource()))
    {
    }

    /// <param name="discovery">Core's adapter discovery.</param>
    /// <param name="readHardware">Replaces the live Windows read, for tests.</param>
    public CoreNicInventory(
        AdapterDiscovery discovery, Func<AdapterDescriptor, AdapterHardwareFacts>? readHardware = null)
    {
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _readHardware = readHardware ?? WindowsAdapterHardware.Read;
    }

    public IReadOnlyList<NicDisplay> GetAll()
        => _discovery.GetAll().Select(ToDisplay).ToList();

    public IReadOnlyList<NicDisplay> GetCandidates()
        => _discovery.GetCandidates().Select(ToDisplay).ToList();

    private NicDisplay ToDisplay(AdapterInfo info)
        => NicDisplay.FromAdapterInfo(info, _readHardware(info.Descriptor));
}
