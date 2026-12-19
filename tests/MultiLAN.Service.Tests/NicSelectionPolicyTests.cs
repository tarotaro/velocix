using System.Net;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net;
using MultiLAN.Service.Nics;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-56: the NIC-selection policy — a lens over the candidate inventory, not a second
/// inventory. Automatic mode is the identity; explicit mode filters bindings/link speeds;
/// <see cref="NicSelectionPolicy.Describe"/> reports which selected NICs are usable right
/// now (disconnect/recovery) without caching any NIC state.
/// </summary>
public class NicSelectionPolicyTests
{
    private static NicBinding Binding(string name, string address = "127.0.0.1", int index = 0)
        => new(name, IPAddress.Parse(address), index);

    private static NicSet Candidates(params string[] names)
    {
        var bindings = names.Select(n => Binding(n)).ToArray();
        var speeds = names.ToDictionary(n => n, _ => 2_500_000_000L, StringComparer.Ordinal);
        return new NicSet(bindings, speeds);
    }

    [Fact]
    public void Default_AutomaticMode_ApplyIsIdentity()
    {
        var policy = new NicSelectionPolicy();
        NicSet candidates = Candidates("ether-a", "ether-b");

        Assert.Equal(IpcNicSelectionMode.Auto, policy.Mode);
        Assert.Empty(policy.Names);
        Assert.Same(candidates, policy.Apply(candidates)); // automatic: untouched set

        IpcNicSelection described = policy.Describe(candidates);
        Assert.Equal(IpcNicSelectionMode.Auto, described.Mode);
        Assert.Empty(described.Names);
        Assert.Equal(string.Empty, described.Detail);
    }

    [Fact]
    public void Explicit_Apply_FiltersBindingsAndSpeeds_PreservingCandidateOrder()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-b" });
        NicSet result = policy.Apply(Candidates("ether-a", "ether-b"));

        Assert.Equal(IpcNicSelectionMode.Explicit, policy.Mode);
        Assert.Equal(new[] { "ether-b" }, result.Bindings.Select(b => b.NicName));
        Assert.Equal(2_500_000_000L, Assert.Single(result.LinkSpeeds).Value);
        Assert.Equal(new[] { "ether-b" }, result.LinkSpeeds.Keys);
    }

    [Fact]
    public void Explicit_MatchingIsCaseInsensitive()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ETHER-B" });

        NicSet result = policy.Apply(Candidates("ether-a", "ether-b"));
        Assert.Equal(new[] { "ether-b" }, result.Bindings.Select(b => b.NicName));
    }

    [Fact]
    public void Explicit_NoCandidateMatches_EmptyEffectiveSet()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "gone" });

        NicSet result = policy.Apply(Candidates("ether-a"));
        Assert.Equal(0, result.Count);
        Assert.Empty(result.LinkSpeeds);
    }

    [Fact]
    public void SetExplicit_EmptyOrNullOrNull_Throws()
    {
        var policy = new NicSelectionPolicy();
        Assert.Throws<ArgumentException>(() => policy.SetExplicit(Array.Empty<string>()));
        Assert.Throws<ArgumentNullException>(() => policy.SetExplicit(null!));
    }

    [Fact]
    public void SetAuto_ReturnsToAutomatic()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-a" });
        policy.SetAuto();

        Assert.Equal(IpcNicSelectionMode.Auto, policy.Mode);
        Assert.Empty(policy.Names);
    }

    [Fact]
    public void Describe_Explicit_SplitsActiveAndUnavailable()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-a", "ether-gone" });

        IpcNicSelection described = policy.Describe(Candidates("ether-a", "ether-b"));

        Assert.Equal(IpcNicSelectionMode.Explicit, described.Mode);
        Assert.Equal(new[] { "ether-a", "ether-gone" }, described.Names);
        Assert.Equal(new[] { "ether-a" }, described.ActiveNames);
        Assert.Equal(new[] { "ether-gone" }, described.UnavailableNames);
        Assert.Contains("ether-gone", described.Detail);
    }

    [Fact]
    public void Describe_Explicit_NothingUsable_ExplainsAutomaticRejoin()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-gone" });

        IpcNicSelection described = policy.Describe(Candidates("ether-a"));

        Assert.Empty(described.ActiveNames);
        Assert.Equal(new[] { "ether-gone" }, described.UnavailableNames);
        Assert.Contains("rejoin automatically", described.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Describe_Explicit_AllUsable_NoWarningDetail()
    {
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-a" });

        IpcNicSelection described = policy.Describe(Candidates("ether-a", "ether-b"));
        Assert.Equal(new[] { "ether-a" }, described.ActiveNames);
        Assert.Empty(described.UnavailableNames);
        Assert.Equal(string.Empty, described.Detail);
    }

    [Fact]
    public void Describe_AfterSelectionDisconnect_RejoinIsPureInventoryView()
    {
        // The policy caches nothing about NICs: the same selection described against a set
        // without the NIC reports it unavailable, and against a set with it reports it usable —
        // exactly the disconnect/recovery behaviour the host gets for free on every refresh.
        var policy = new NicSelectionPolicy();
        policy.SetExplicit(new[] { "ether-a" });

        Assert.Single(policy.Describe(Candidates("ether-a")).ActiveNames);
        Assert.Equal(new[] { "ether-a" }, policy.Describe(Candidates("ether-b")).UnavailableNames);
        Assert.Single(policy.Describe(Candidates("ether-a", "ether-b")).ActiveNames);
    }
}
