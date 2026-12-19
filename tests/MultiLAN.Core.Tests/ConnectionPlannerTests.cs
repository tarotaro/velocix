using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

public class ConnectionPlannerTests
{
    private static NicBinding Nic(string name, string ip, int idx) => new(name, IPAddress.Parse(ip), idx);

    private static readonly NicBinding A = Nic("NIC-A", "192.168.1.10", 10);
    private static readonly NicBinding B = Nic("NIC-B", "192.168.1.11", 11);
    private static readonly NicBinding C = Nic("NIC-C", "192.168.1.12", 12);

    [Fact]
    public void RoundRobin_DistributesEvenlyAcrossTwoNics()
    {
        var plan = new ConnectionPlanner(new[] { A, B }).Plan(8, LoadBalancingStrategy.RoundRobin);
        Assert.Equal(8, plan.Count);
        Assert.Equal(4, plan.Count(p => p.NicName == "NIC-A"));
        Assert.Equal(4, plan.Count(p => p.NicName == "NIC-B"));
        // Interleaved, not blocked.
        Assert.Equal("NIC-A", plan[0].NicName);
        Assert.Equal("NIC-B", plan[1].NicName);
    }

    [Fact]
    public void RoundRobin_ThreeNics()
    {
        var plan = new ConnectionPlanner(new[] { A, B, C }).Plan(9, LoadBalancingStrategy.RoundRobin);
        Assert.Equal(3, plan.Count(p => p.NicName == "NIC-A"));
        Assert.Equal(3, plan.Count(p => p.NicName == "NIC-B"));
        Assert.Equal(3, plan.Count(p => p.NicName == "NIC-C"));
    }

    [Fact]
    public void Weighted_FavoursFasterNicProportionally()
    {
        var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000 };
        var plan = new ConnectionPlanner(new[] { A, B }, speeds).Plan(100, LoadBalancingStrategy.WeightedByLinkSpeed);
        int a = plan.Count(p => p.NicName == "NIC-A");
        int b = plan.Count(p => p.NicName == "NIC-B");
        Assert.Equal(100, a + b);
        // 10G:2.5G = 80:20.
        Assert.InRange(a, 78, 82);
        Assert.InRange(b, 18, 22);
    }

    [Fact]
    public void LeastConnections_BalancesEvenlyForUniformAssignment()
    {
        var plan = new ConnectionPlanner(new[] { A, B, C }).Plan(7, LoadBalancingStrategy.LeastConnections);
        // 7 across 3 -> 3,2,2 in some order.
        var counts = new[] { "NIC-A", "NIC-B", "NIC-C" }.Select(n => plan.Count(p => p.NicName == n)).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 2, 2, 3 }, counts);
    }

    [Fact]
    public void Adaptive_InStaticPlanner_DegradesToLinkSpeedPrior()
    {
        // ConnectionPlanner has no runtime feedback, so Adaptive must not throw: it degrades
        // to the weighted link-speed prior (same batch as WeightedByLinkSpeed).
        var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000 };
        var planner = new ConnectionPlanner(new[] { A, B }, speeds);

        var adaptive = planner.Plan(100, LoadBalancingStrategy.Adaptive);
        var weighted = planner.Plan(100, LoadBalancingStrategy.WeightedByLinkSpeed);

        Assert.Equal(weighted.Select(n => n.NicName), adaptive.Select(n => n.NicName));
    }

    [Fact]
    public void ZeroConnections_YieldsEmptyPlan()
    {
        Assert.Empty(new ConnectionPlanner(new[] { A }).Plan(0, LoadBalancingStrategy.RoundRobin));
    }

    [Fact]
    public void NoNics_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ConnectionPlanner(Array.Empty<NicBinding>()));
    }
}
