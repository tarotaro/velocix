using MultiLAN.Core.Net;

namespace MultiLAN.Core.Balancing;

public enum LoadBalancingStrategy
{
    RoundRobin,
    WeightedByLinkSpeed,
    LeastConnections,

    /// <summary>
    /// Runtime-feedback NIC selection: a smoothed, hysteresis-damped score from live
    /// per-NIC observations (link speed, active load, connect success/latency, recent
    /// throughput) picks the NIC for each new connection. Dynamic — it only has effect
    /// through <see cref="MultiLAN.Core.Engine.ConnectionEngine"/>, which owns the live
    /// <see cref="AdaptiveNicBalancer"/>. <see cref="ConnectionPlanner"/> is a static batch
    /// planner with no runtime feedback, so there it degrades to the link-speed prior
    /// (the balancer's own cold-start behaviour) — see <see cref="ConnectionPlanner.Plan"/>.
    /// </summary>
    Adaptive,
}

/// <summary>
/// Assigns N connection slots across the available NIC bindings. Pure and deterministic
/// so distribution behaviour is unit-testable without opening sockets.
///
/// Phase 1 implements the mechanism that distinct connections (not a split single TCP
/// stream) fan out across physical NICs — the basis for application-level aggregation.
/// Adaptive bandwidth balancing (the product default) is a later phase and is not here.
/// </summary>
public sealed class ConnectionPlanner
{
    private readonly IReadOnlyList<NicWeight> _nics;

    public ConnectionPlanner(IEnumerable<NicBinding> nics, IReadOnlyDictionary<string, long>? linkSpeeds = null)
        : this(nics, n => linkSpeeds?.GetValueOrDefault(n.NicName) ?? 0)
    {
    }

    internal static ConnectionPlanner ForBindings(IEnumerable<NicBinding> nics, IReadOnlyDictionary<NicBinding, long>? speeds)
        => new(nics, n => speeds?.GetValueOrDefault(n) ?? 0);

    private ConnectionPlanner(IEnumerable<NicBinding> nics, Func<NicBinding, long> getSpeed)
    {
        var list = new List<NicWeight>();
        foreach (var n in nics)
        {
            long speed = Math.Max(1, getSpeed(n));
            list.Add(new NicWeight(n, speed));
        }
        _nics = list;
        if (_nics.Count == 0)
            throw new ArgumentException("At least one NIC binding is required.", nameof(nics));
    }

    /// <summary>Returns, for each of <paramref name="connectionCount"/> slots, the NIC it is assigned to.</summary>
    public IReadOnlyList<NicBinding> Plan(int connectionCount, LoadBalancingStrategy strategy)
    {
        if (connectionCount < 0)
            throw new ArgumentOutOfRangeException(nameof(connectionCount));

        return strategy switch
        {
            LoadBalancingStrategy.RoundRobin => PlanRoundRobin(connectionCount),
            LoadBalancingStrategy.WeightedByLinkSpeed => PlanWeighted(connectionCount),
            LoadBalancingStrategy.LeastConnections => PlanLeastConnections(connectionCount),
            // Adaptive has no runtime feedback in a static batch plan, so it degrades to
            // its link-speed prior — the same weighting the AdaptiveNicBalancer uses before
            // it has observed any traffic. Keeping the enum total here avoids throwing for a
            // caller that plans Adaptive without an engine; the live behaviour lives in
            // ConnectionEngine via AdaptiveNicBalancer.
            LoadBalancingStrategy.Adaptive => PlanWeighted(connectionCount),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy)),
        };
    }

    private IReadOnlyList<NicBinding> PlanRoundRobin(int count)
    {
        var result = new List<NicBinding>(count);
        for (int i = 0; i < count; i++)
            result.Add(_nics[i % _nics.Count].Binding);
        return result;
    }

    // Deterministic weighted interleave: largest-remainder style so proportions track weights.
    private IReadOnlyList<NicBinding> PlanWeighted(int count)
    {
        var result = new List<NicBinding>(count);
        var credit = new double[_nics.Count];
        double totalWeight = _nics.Sum(n => (double)n.Weight);
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < _nics.Count; j++)
                credit[j] += _nics[j].Weight / totalWeight;

            int pick = 0;
            for (int j = 1; j < _nics.Count; j++)
                if (credit[j] > credit[pick]) pick = j;

            credit[pick] -= 1.0;
            result.Add(_nics[pick].Binding);
        }
        return result;
    }

    private IReadOnlyList<NicBinding> PlanLeastConnections(int count)
    {
        var result = new List<NicBinding>(count);
        var assigned = new int[_nics.Count];
        for (int i = 0; i < count; i++)
        {
            int pick = 0;
            for (int j = 1; j < _nics.Count; j++)
                if (assigned[j] < assigned[pick]) pick = j;
            assigned[pick]++;
            result.Add(_nics[pick].Binding);
        }
        return result;
    }

    private readonly record struct NicWeight(NicBinding Binding, long Weight);
}
