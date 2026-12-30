using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>Synthetic adapter fixtures for the CLI NIC-selection tests (no OS calls).</summary>
internal static class TestData
{
    public static AdapterInfo Adapter(
        string name,
        string id,
        int ipv4Index = 10,
        string? ipv4 = "192.168.1.10",
        string? ipv6 = null,
        bool isCandidate = true,
        string exclusionReason = "",
        long speed = 2_500_000_000)
    {
        var unicast = new List<IpAddressInfo>();
        if (ipv4 is not null) unicast.Add(new IpAddressInfo(IPAddress.Parse(ipv4), 24));
        if (ipv6 is not null) unicast.Add(new IpAddressInfo(IPAddress.Parse(ipv6), 64));
        var descriptor = new AdapterDescriptor
        {
            Id = id,
            Name = name,
            Description = name + " (test)",
            IPv4InterfaceIndex = ipv4Index,
            IPv6InterfaceIndex = ipv4Index + 100,
            InterfaceType = NetworkInterfaceType.Ethernet,
            OperationalStatus = OperationalStatus.Up,
            SpeedBitsPerSecond = speed,
            Mtu = 1500,
            MacAddress = "00:11:22:33:44:55",
            UnicastAddresses = unicast,
        };
        return new AdapterInfo
        {
            Descriptor = descriptor,
            IsCandidate = isCandidate,
            ExclusionReason = exclusionReason,
        };
    }
}

/// <summary>
/// VELO-12: <c>--nic-exact</c> resolution rules and the unchanged legacy <c>--nic</c>
/// substring behaviour. All data is synthetic.
/// </summary>
public class NicSelectionTests
{
    private static readonly AdapterInfo Ethernet =
        TestData.Adapter("Ethernet", "{11111111-1111-1111-1111-111111111111}", ipv4Index: 12, ipv4: "192.168.1.10");

    private static readonly AdapterInfo Ethernet2 =
        TestData.Adapter("Ethernet 2", "{22222222-2222-2222-2222-222222222222}", ipv4Index: 15, ipv4: "192.168.2.10");

    private static readonly AdapterInfo Tailscale =
        TestData.Adapter("Tailscale", "{33333333-3333-3333-3333-333333333333}", ipv4Index: 20,
            ipv4: "100.64.0.1", isCandidate: false, exclusionReason: "virtual/VPN adapter");

    private static AdapterInfo[] TwoNicSystems() => new[] { Ethernet, Ethernet2, Tailscale };

    // --- unique resolution -------------------------------------------------

    [Fact]
    public void ResolveExact_UniqueName_ReturnsBinding()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "Ethernet");

        Assert.Equal(NicExactOutcome.Found, r.Outcome);
        Assert.Same(Ethernet, r.Adapter);
        Assert.NotNull(r.Binding);
        Assert.Equal("Ethernet", r.Binding!.NicName);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), r.Binding.LocalAddress);
        Assert.Equal(12, r.Binding.InterfaceIndex);
    }

    [Fact]
    public void ResolveExact_NameMatchIsCaseInsensitive()
    {
        Assert.Equal(NicExactOutcome.Found, NicSelection.ResolveExact(TwoNicSystems(), "ETHERNET").Outcome);
        Assert.Equal(NicExactOutcome.Found, NicSelection.ResolveExact(TwoNicSystems(), "ethernet 2").Outcome);
    }

    [Fact]
    public void ResolveExact_ByAdapterId_ReturnsBinding()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "{22222222-2222-2222-2222-222222222222}");

        Assert.Equal(NicExactOutcome.Found, r.Outcome);
        Assert.Same(Ethernet2, r.Adapter);
        Assert.Equal(15, r.Binding!.InterfaceIndex);
    }

    [Fact]
    public void ResolveExact_AdapterIdMatchIsCaseInsensitive()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "{11111111-1111-1111-1111-111111111111}");
        Assert.Equal(NicExactOutcome.Found, r.Outcome);
        Assert.Same(Ethernet, r.Adapter);
    }

    [Fact]
    public void ResolveExact_ByIfIndex_ReturnsBinding()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "15");

        Assert.Equal(NicExactOutcome.Found, r.Outcome);
        Assert.Same(Ethernet2, r.Adapter);
        Assert.Equal("Ethernet 2", r.Binding!.NicName);
    }

    [Fact]
    public void ResolveExact_IfIndexZeroNeverMatches()
    {
        // 0 means "unknown index" and must never select an adapter.
        AdapterInfo unknownIndex = TestData.Adapter("Odd Nic", "{44444444-0000-0000-0000-000000000000}",
            ipv4Index: 0, ipv4: "10.99.0.5");

        NicExactResolution r = NicSelection.ResolveExact(new[] { Ethernet, unknownIndex }, "0");

        Assert.Equal(NicExactOutcome.NotFound, r.Outcome);
        Assert.Empty(r.Matches);
    }

    // --- distinct failure outcomes ----------------------------------------

    [Fact]
    public void ResolveExact_NoMatch_IsNotFound()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "No Such Adapter");

        Assert.Equal(NicExactOutcome.NotFound, r.Outcome);
        Assert.Null(r.Adapter);
        Assert.Null(r.Binding);
        Assert.Empty(r.Matches);
    }

    [Fact]
    public void ResolveExact_EmptyAdapterList_IsNotFound()
    {
        NicExactResolution r = NicSelection.ResolveExact(Array.Empty<AdapterInfo>(), "Ethernet");
        Assert.Equal(NicExactOutcome.NotFound, r.Outcome);
    }

    [Fact]
    public void ResolveExact_IsNotASubstringMatch()
    {
        // Legacy --nic would substring-match "Ethernet" inside "Ethernet 2";
        // --nic-exact must NOT (exact equality only).
        AdapterInfo[] onlyEthernet2 = new[] { Ethernet2 };

        NicExactResolution r = NicSelection.ResolveExact(onlyEthernet2, "Ethernet");

        Assert.Equal(NicExactOutcome.NotFound, r.Outcome);
    }

    [Fact]
    public void ResolveExact_DoesNotTrimWhitespace()
    {
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), " Ethernet ");
        Assert.Equal(NicExactOutcome.NotFound, r.Outcome);
    }

    [Fact]
    public void ResolveExact_DuplicateNames_AreAmbiguous()
    {
        // Two adapters sharing the exact same name: exact selection must refuse to guess.
        AdapterInfo duplicate = TestData.Adapter("Ethernet", "{55555555-5555-5555-5555-555555555555}",
            ipv4Index: 30, ipv4: "192.168.9.10");

        NicExactResolution r = NicSelection.ResolveExact(new[] { Ethernet, duplicate }, "Ethernet");

        Assert.Equal(NicExactOutcome.Ambiguous, r.Outcome);
        Assert.Equal(2, r.Matches.Count);
        Assert.Null(r.Adapter);
        Assert.Null(r.Binding);
    }

    [Fact]
    public void ResolveExact_CrossFieldCollision_IsAmbiguous()
    {
        // "7" matches one adapter by name and another by IPv4 ifIndex -> ambiguous.
        AdapterInfo namedSeven = TestData.Adapter("7", "{66666666-6666-6666-6666-666666666666}",
            ipv4Index: 99, ipv4: "192.168.7.10");
        AdapterInfo indexSeven = TestData.Adapter("Index Seven", "{88888888-8888-8888-8888-888888888888}",
            ipv4Index: 7, ipv4: "192.168.8.10");

        NicExactResolution r = NicSelection.ResolveExact(new[] { namedSeven, indexSeven }, "7");

        Assert.Equal(NicExactOutcome.Ambiguous, r.Outcome);
        Assert.Equal(2, r.Matches.Count);
    }

    [Fact]
    public void ResolveExact_NonCandidateAdapter_IsExcludedWithReason()
    {
        // An exact match on an excluded adapter (e.g. Tailscale) is a distinct
        // outcome from "not found", and carries the filter's exclusion reason.
        NicExactResolution r = NicSelection.ResolveExact(TwoNicSystems(), "Tailscale");

        Assert.Equal(NicExactOutcome.Excluded, r.Outcome);
        Assert.Same(Tailscale, r.Adapter);
        Assert.Null(r.Binding);
        Assert.Equal("virtual/VPN adapter", r.Detail);
    }

    [Fact]
    public void ResolveExact_CandidateWithoutUsableIPv4_IsNoUsableIPv4()
    {
        // A candidate that only has a routable IPv6 address cannot be bound
        // (bindings are IPv4-based) — distinct outcome from Excluded/NotFound.
        AdapterInfo ipv6Only = TestData.Adapter("IPv6 Only", "{77777777-7777-7777-7777-777777777777}",
            ipv4Index: 0, ipv4: null, ipv6: "fd00::5");

        NicExactResolution r = NicSelection.ResolveExact(new[] { ipv6Only }, "IPv6 Only");

        Assert.Equal(NicExactOutcome.NoUsableAddress, r.Outcome);
        Assert.Same(ipv6Only, r.Adapter);
        Assert.Null(r.Binding);
    }

    // --- legacy --nic behaviour (must stay unchanged) ----------------------

    [Fact]
    public void ApplyPartialFilter_LegacySubstringBehaviourUnchanged()
    {
        var bindings = new[]
        {
            new NicBinding("Ethernet", IPAddress.Parse("192.168.1.10"), 12),
            new NicBinding("Ethernet 2", IPAddress.Parse("192.168.2.10"), 15),
            new NicBinding("Killer E3100G", IPAddress.Parse("192.168.3.10"), 18),
        };

        // Substring, case-insensitive — the documented legacy behaviour.
        Assert.Equal(2, NicSelection.ApplyPartialFilter(bindings, "Ethernet").Count);
        Assert.Single(NicSelection.ApplyPartialFilter(bindings, "net 2"));
        Assert.Equal("Ethernet 2", NicSelection.ApplyPartialFilter(bindings, "NET 2")[0].NicName);
        Assert.Equal("Killer E3100G", NicSelection.ApplyPartialFilter(bindings, "G")[0].NicName);
        Assert.Empty(NicSelection.ApplyPartialFilter(bindings, "no-such-nic"));
    }

    [Fact]
    public void ApplyPartialFilter_MatchesMultipleAdapters_IsAllowed()
    {
        // The legacy flag intentionally keeps matching several adapters; the
        // ambiguity guard for acceptance runs is --nic-exact, not this filter.
        var bindings = new[]
        {
            new NicBinding("Ethernet", IPAddress.Parse("192.168.1.10"), 12),
            new NicBinding("Ethernet 2", IPAddress.Parse("192.168.2.10"), 15),
        };

        IReadOnlyList<NicBinding> filtered = NicSelection.ApplyPartialFilter(bindings, "Ethernet");

        Assert.Equal(2, filtered.Count);
    }

    // --- argument-pair validation ------------------------------------------

    [Fact]
    public void ValidateMutuallyExclusive_BothFlagsIsAnError()
    {
        string? error = NicSelection.ValidateMutuallyExclusive("Ethernet", "Ethernet");
        Assert.NotNull(error);
        Assert.Contains("mutually exclusive", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateMutuallyExclusive_EitherFlagOrNeitherIsFine()
    {
        Assert.Null(NicSelection.ValidateMutuallyExclusive("Ethernet", null));
        Assert.Null(NicSelection.ValidateMutuallyExclusive(null, "Ethernet"));
        Assert.Null(NicSelection.ValidateMutuallyExclusive(null, null));
    }
}
