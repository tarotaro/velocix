using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Datagram;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Pure, deterministic tests for the UDP flow-distribution selector (VELO-52): the per-flow
/// NIC assignment contract (round-robin / weighted / least-connections / adaptive-degrades),
/// the empty-set fail-safe and the release accounting. No sockets are opened.
/// </summary>
public class DatagramFlowNicSelectorTests
{
    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);

    [Fact]
    public void Constructor_RejectsEmptyNicSet()
    {
        Assert.Throws<ArgumentException>(() => new DatagramFlowNicSelector(Array.Empty<NicBinding>(), LoadBalancingStrategy.RoundRobin));
    }

    [Fact]
    public void RoundRobin_CyclesThroughBindingsInOrder()
    {
        var a = Nic("a"); var b = Nic("b"); var c = Nic("c");
        var selector = new DatagramFlowNicSelector(new[] { a, b, c }, LoadBalancingStrategy.RoundRobin);

        var picks = Enumerable.Range(0, 7).Select(_ => selector.Select()).ToList();

        Assert.Equal(new[] { a, b, c, a, b, c, a }, picks);
    }

    [Fact]
    public void Weighted_DistributesProportionallyToLinkSpeed()
    {
        var fast = Nic("fast"); var slow = Nic("slow");
        var speeds = new Dictionary<string, long> { ["fast"] = 3_000, ["slow"] = 1_000 };
        var selector = new DatagramFlowNicSelector(new[] { fast, slow }, LoadBalancingStrategy.WeightedByLinkSpeed, speeds);

        var picks = Enumerable.Range(0, 8).Select(_ => selector.Select()).ToList();

        // 3:1 weighting over 8 flows → 6 fast, 2 slow.
        Assert.Equal(6, picks.Count(p => p == fast));
        Assert.Equal(2, picks.Count(p => p == slow));
    }

    [Fact]
    public void Adaptive_DegradesToWeightedPrior()
    {
        var fast = Nic("fast"); var slow = Nic("slow");
        var speeds = new Dictionary<string, long> { ["fast"] = 3_000, ["slow"] = 1_000 };
        var adaptive = new DatagramFlowNicSelector(new[] { fast, slow }, LoadBalancingStrategy.Adaptive, speeds);
        var weighted = new DatagramFlowNicSelector(new[] { fast, slow }, LoadBalancingStrategy.WeightedByLinkSpeed, speeds);

        var adaptivePicks = Enumerable.Range(0, 8).Select(_ => adaptive.Select()).ToList();
        var weightedPicks = Enumerable.Range(0, 8).Select(_ => weighted.Select()).ToList();

        Assert.Equal(weightedPicks, adaptivePicks);
    }

    [Fact]
    public void LeastConnections_PrefersTheNicWithFewestLiveFlows()
    {
        var a = Nic("a"); var b = Nic("b");
        var selector = new DatagramFlowNicSelector(new[] { a, b }, LoadBalancingStrategy.LeastConnections);

        // First two flows balance one each (ties break by order: a then b).
        NicBinding first = selector.Select();
        NicBinding second = selector.Select();
        Assert.Equal(a, first);
        Assert.Equal(b, second);

        // Release 'a' → it now has the fewest live flows, so the next flow picks 'a'.
        selector.Release(a);
        Assert.Equal(a, selector.Select());
    }

    [Fact]
    public void Release_IsToleratedWhenNothingToRelease_AndNeverGoesNegative()
    {
        var a = Nic("a"); var b = Nic("b");
        var selector = new DatagramFlowNicSelector(new[] { a, b }, LoadBalancingStrategy.LeastConnections);

        // Releasing before any select, and releasing an unknown binding, must not throw or
        // corrupt the counts (would otherwise skew least-connections).
        selector.Release(a);
        selector.Release(Nic("unknown"));

        // Both NICs still start at zero live flows → ties break by order: a, then b.
        Assert.Equal(a, selector.Select());
        Assert.Equal(b, selector.Select());
    }
}
