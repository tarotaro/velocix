using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Production <see cref="IDatagramFlowNicSelector"/>: assigns each new UDP flow to a NIC
/// using the same deterministic strategies as the TCP batch planner
/// (<see cref="ConnectionPlanner"/>), but incrementally — flows arrive one at a time over
/// the life of a relay rather than in one fixed-size batch, so this keeps rolling state
/// instead of planning N slots up front.
///
/// Thread-safe: a relay's accept loop calls <see cref="Select"/> while per-flow pumps call
/// <see cref="Release"/>, so all state transitions are guarded by a single lock.
///
/// Strategies (ADR 0009 decision 3 reuses the existing distribution contract per flow):
/// <list type="bullet">
///   <item><b>RoundRobin</b> — rotate through the bindings in order.</item>
///   <item><b>WeightedByLinkSpeed</b> — deterministic largest-remainder interleave by link
///   speed, identical in shape to <see cref="ConnectionPlanner"/>'s weighted plan.</item>
///   <item><b>LeastConnections</b> — pick the binding with the fewest live flows, breaking
///   ties by binding order; this is the only load-aware strategy, so it is the only one
///   that consumes <see cref="Release"/>.</item>
///   <item><b>Adaptive</b> — degrades to the weighted link-speed prior here, exactly as the
///   static planner does: adaptive needs the TCP engine's live runtime feedback, which the
///   user-mode UDP relay does not wire up, so it must not masquerade as the full behaviour
///   (honest-reporting principle).</item>
/// </list>
/// </summary>
public sealed class DatagramFlowNicSelector : IDatagramFlowNicSelector
{
    private readonly object _gate = new();
    private readonly NicWeight[] _nics;
    private readonly LoadBalancingStrategy _strategy;

    // Round-robin cursor.
    private int _rrIndex;
    // Weighted largest-remainder credits (parallel to _nics).
    private readonly double[] _credit;
    private readonly double _totalWeight;
    // Live flow count per NIC, used by least-connections and surfaced for observability.
    private readonly int[] _active;

    public DatagramFlowNicSelector(
        IEnumerable<NicBinding> nics,
        LoadBalancingStrategy strategy,
        IReadOnlyDictionary<string, long>? linkSpeeds = null)
    {
        ArgumentNullException.ThrowIfNull(nics);

        var list = new List<NicWeight>();
        foreach (NicBinding n in nics)
        {
            long speed = linkSpeeds is not null && linkSpeeds.TryGetValue(n.NicName, out long s) && s > 0 ? s : 1;
            list.Add(new NicWeight(n, speed));
        }

        if (list.Count == 0)
            throw new ArgumentException("At least one NIC binding is required.", nameof(nics));

        _nics = list.ToArray();
        _strategy = strategy;
        _credit = new double[_nics.Length];
        _active = new int[_nics.Length];
        _totalWeight = _nics.Sum(n => (double)n.Weight);
    }

    /// <summary>Number of NIC bindings this selector distributes flows across.</summary>
    public int NicCount => _nics.Length;

    public NicBinding Select()
    {
        lock (_gate)
        {
            int pick = _strategy switch
            {
                LoadBalancingStrategy.RoundRobin => PickRoundRobin(),
                LoadBalancingStrategy.LeastConnections => PickLeastConnections(),
                // Weighted and Adaptive both use the deterministic link-speed interleave:
                // Adaptive has no runtime feedback outside the TCP engine, so it degrades to
                // the weighted prior rather than pretending to adapt.
                _ => PickWeighted(),
            };

            _active[pick]++;
            return _nics[pick].Binding;
        }
    }

    public void Release(NicBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        lock (_gate)
        {
            for (int i = 0; i < _nics.Length; i++)
            {
                if (!ReferenceEquals(_nics[i].Binding, binding) && !_nics[i].Binding.Equals(binding))
                    continue;
                if (_active[i] > 0) _active[i]--;
                return;
            }
        }
    }

    private int PickRoundRobin()
    {
        int pick = _rrIndex;
        _rrIndex = (_rrIndex + 1) % _nics.Length;
        return pick;
    }

    private int PickWeighted()
    {
        for (int j = 0; j < _nics.Length; j++)
            _credit[j] += _nics[j].Weight / _totalWeight;

        int pick = 0;
        for (int j = 1; j < _nics.Length; j++)
            if (_credit[j] > _credit[pick]) pick = j;

        _credit[pick] -= 1.0;
        return pick;
    }

    private int PickLeastConnections()
    {
        int pick = 0;
        for (int j = 1; j < _nics.Length; j++)
            if (_active[j] < _active[pick]) pick = j;
        return pick;
    }

    private readonly record struct NicWeight(NicBinding Binding, long Weight);
}
