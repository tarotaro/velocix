using MultiLAN.Core.Models;

namespace MultiLAN.Core.Detection;

/// <summary>Combines an <see cref="INetworkAdapterSource"/> with the <see cref="AdapterFilter"/> policy.</summary>
public sealed class AdapterDiscovery
{
    private readonly INetworkAdapterSource _source;
    private readonly AdapterFilterOptions _options;

    public AdapterDiscovery(INetworkAdapterSource source, AdapterFilterOptions? options = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _options = options ?? new AdapterFilterOptions();
    }

    /// <summary>All adapters, classified (candidates and excluded).</summary>
    public IReadOnlyList<AdapterInfo> GetAll() => AdapterFilter.Classify(_source.GetAdapters(), _options);

    /// <summary>Only usable physical candidates.</summary>
    public IReadOnlyList<AdapterInfo> GetCandidates() => GetAll().Where(a => a.IsCandidate).ToList();
}
