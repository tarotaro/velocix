using MultiLAN.Core.Models;

namespace MultiLAN.Core.Detection;

/// <summary>
/// Supplies raw adapter descriptors. Abstracted so the discovery/filter pipeline
/// can be driven by synthetic data in tests and by the live OS at runtime.
/// </summary>
public interface INetworkAdapterSource
{
    IReadOnlyList<AdapterDescriptor> GetAdapters();
}
