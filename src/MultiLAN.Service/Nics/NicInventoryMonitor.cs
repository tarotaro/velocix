using MultiLAN.Core.Detection;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;

namespace MultiLAN.Service.Nics;

/// <summary>
/// Owns the service's view of the machine's NICs: Core's <see cref="AdapterDiscovery"/>
/// (detection + virtual/VPN filtering — no re-implementation here) plus the derived
/// <see cref="NicBinding"/> set the engine session uses, with change detection so the
/// engine session can be rebuilt when the candidate set changes (sleep/resume, USB NIC
/// plug/unplug, link changes).
///
/// The host drives <see cref="Refresh"/> on a periodic timer; every refresh re-runs
/// detection and compares the resulting binding set ordinally against the previous one.
/// </summary>
public sealed class NicInventoryMonitor
{
    private readonly AdapterDiscovery _discovery;
    private readonly object _lock = new();

    private IReadOnlyList<AdapterInfo> _all = Array.Empty<AdapterInfo>();
    private IReadOnlyList<AdapterInfo> _candidates = Array.Empty<AdapterInfo>();
    private NicSet _bindings = NicSet.Empty;
    private NicSet _selectableBindings = NicSet.Empty;
    private bool _started;

    public NicInventoryMonitor(INetworkAdapterSource adapterSource, AdapterFilterOptions? filterOptions = null)
    {
        ArgumentNullException.ThrowIfNull(adapterSource);
        _discovery = new AdapterDiscovery(adapterSource, filterOptions);
    }

    /// <summary>All classified adapters from the most recent refresh.</summary>
    public IReadOnlyList<AdapterInfo> GetAll()
    {
        lock (_lock) return _all;
    }

    /// <summary>Physical candidate adapters from the most recent refresh.</summary>
    public IReadOnlyList<AdapterInfo> GetCandidates()
    {
        lock (_lock) return _candidates;
    }

    /// <summary>The current engine binding set (first usable IPv4 per candidate) plus link speeds.</summary>
    public NicSet CurrentBindings
    {
        get { lock (_lock) return _bindings; }
    }

    /// <summary>Bindings available to explicit selection, including currently usable Wi-Fi.</summary>
    public NicSet CurrentSelectableBindings
    {
        get { lock (_lock) return _selectableBindings; }
    }

    /// <summary>True once <see cref="Refresh"/> has run at least once.</summary>
    public bool HasStarted
    {
        get { lock (_lock) return _started; }
    }

    /// <summary>
    /// Re-runs detection, updates the cached inventory and reports whether the engine
    /// binding set changed. Detection failures propagate to the caller (the host logs and
    /// keeps the previous inventory).
    /// </summary>
    /// <returns>The refreshed state; <see cref="RefreshResult.Changed"/> is true when the
    /// binding set differs from the previous one (the engine session should be rebuilt).</returns>
    public RefreshResult Refresh()
    {
        IReadOnlyList<AdapterInfo> all = _discovery.GetAll();
        IReadOnlyList<AdapterInfo> candidates = all.Where(a => a.IsCandidate).ToList();
        IReadOnlyList<AdapterInfo> selectable = all.Where(a => a.IsExplicitlySelectable).ToList();

        static NicSet BuildBindings(IReadOnlyList<AdapterInfo> adapters)
        {
            var bindings = new List<NicBinding>(adapters.Count);
            var speeds = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (AdapterInfo adapter in adapters)
            {
                NicBinding? binding = NicBinding.FromAdapterIPv4(adapter);
                if (binding is null) continue;
                bindings.Add(binding);
                speeds[binding.NicName] = adapter.Descriptor.SpeedBitsPerSecond;
            }
            return new NicSet(bindings, speeds);
        }

        NicSet candidateBindings = BuildBindings(candidates);
        NicSet selectableBindings = BuildBindings(selectable);

        NicSet previous;
        NicSet previousSelectable;
        bool changed;
        lock (_lock)
        {
            previous = _bindings;
            previousSelectable = _selectableBindings;
            changed = !_started || !NicSet.SameSet(previous, candidateBindings) ||
                !NicSet.SameSet(previousSelectable, selectableBindings);
            _all = all;
            _candidates = candidates;
            _bindings = candidateBindings;
            _selectableBindings = selectableBindings;
            _started = true;
        }

        return new RefreshResult(all, candidates, _bindings, changed);
    }

    /// <summary>One refreshed inventory snapshot produced by <see cref="Refresh"/>.</summary>
    public sealed record RefreshResult(
        IReadOnlyList<AdapterInfo> All,
        IReadOnlyList<AdapterInfo> Candidates,
        NicSet Bindings,
        bool Changed);
}

/// <summary>
/// The engine-facing projection of the candidate inventory: one <see cref="NicBinding"/>
/// per candidate plus per-NIC link speeds. Two sets are equal when they contain the same
/// (name, address, index) tuples — order-insensitive, because the engine re-plans anyway.
/// </summary>
public sealed record NicSet(IReadOnlyList<NicBinding> Bindings, IReadOnlyDictionary<string, long> LinkSpeeds)
{
    public static readonly NicSet Empty = new(Array.Empty<NicBinding>(), new Dictionary<string, long>(StringComparer.Ordinal));

    public int Count => Bindings.Count;

    public static bool SameSet(NicSet a, NicSet b)
    {
        if (a.Count != b.Count) return false;
        var left = a.Bindings.Select(Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var right = b.Bindings.Select(Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        return left.AsSpan().SequenceEqual(right);

        static string Key(NicBinding binding) => $"{binding.NicName}|{binding.LocalAddress}|{binding.InterfaceIndex}";
    }
}
