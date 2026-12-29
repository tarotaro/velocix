using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Contract tests for the common, family-safe NIC source selection API shared by the TCP
/// and UDP paths (<see cref="NicBinding.FromAdapter"/> and the IPv4/IPv6 helpers). Pure
/// logic — runs on macOS/Linux with no network (ADR 0009 split #1 test strategy).
/// </summary>
public class NicBindingSelectionTests
{
    private static AdapterInfo Candidate(params IpAddressInfo[] addresses) => new()
    {
        Descriptor = new AdapterDescriptor
        {
            Id = "{nic}",
            Name = "nic0",
            Description = "Test NIC",
            InterfaceType = NetworkInterfaceType.Ethernet,
            OperationalStatus = OperationalStatus.Up,
            IPv4InterfaceIndex = 12,
            IPv6InterfaceIndex = 34,
            UnicastAddresses = addresses,
        },
        IsCandidate = true,
    };

    [Theory]
    [InlineData("0.0.0.0", "192.0.2.1", 24, 12)]
    [InlineData("::", "2001:db8::1", 64, 34)]
    [InlineData("::%34", "2001:db8::1", 64, 34)]
    public void UnspecifiedAddress_IsSkippedByClassificationAndBinding(
        string unspecified, string usable, int prefixLength, int expectedIndex)
    {
        var wildcard = new IpAddressInfo(IPAddress.Parse(unspecified), prefixLength);
        var source = new IpAddressInfo(IPAddress.Parse(usable), prefixLength);
        var options = new AdapterFilterOptions();
        var family = source.Address.AddressFamily;

        var onlyWildcard = AdapterFilter.Classify(Candidate(wildcard).Descriptor, options);
        Assert.False(onlyWildcard.IsCandidate);
        Assert.Null(NicBinding.FromAdapter(onlyWildcard, family));

        var mixed = AdapterFilter.Classify(Candidate(wildcard, source).Descriptor, options);
        Assert.True(mixed.IsCandidate);
        var binding = NicBinding.FromAdapter(mixed, family);
        Assert.NotNull(binding);
        Assert.Equal(source.Address, binding.LocalAddress);
        Assert.Equal(expectedIndex, binding.InterfaceIndex);
    }

    [Fact]
    public void FromAdapterIPv4_PicksIPv4_WithIPv4InterfaceIndex()
    {
        var adapter = Candidate(
            new IpAddressInfo(IPAddress.Parse("fd00::1"), 64),
            new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24));

        var binding = NicBinding.FromAdapterIPv4(adapter);

        Assert.NotNull(binding);
        Assert.Equal(AddressFamily.InterNetwork, binding!.Family);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), binding.LocalAddress);
        Assert.Equal(12, binding.InterfaceIndex); // IPv4 ifIndex, not IPv6
    }

    [Fact]
    public void FromAdapterIPv6_PicksIPv6_WithIPv6InterfaceIndex()
    {
        var adapter = Candidate(
            new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24),
            new IpAddressInfo(IPAddress.Parse("fd00::1"), 64));

        var binding = NicBinding.FromAdapterIPv6(adapter);

        Assert.NotNull(binding);
        Assert.Equal(AddressFamily.InterNetworkV6, binding!.Family);
        Assert.Equal(IPAddress.Parse("fd00::1"), binding.LocalAddress);
        Assert.Equal(34, binding.InterfaceIndex); // IPv6 ifIndex, not IPv4
    }

    [Fact]
    public void FromAdapterIPv4_SkipsApipaLinkLocal()
    {
        var adapter = Candidate(
            new IpAddressInfo(IPAddress.Parse("169.254.10.10"), 16),
            new IpAddressInfo(IPAddress.Parse("10.0.0.5"), 8));

        var binding = NicBinding.FromAdapterIPv4(adapter);

        Assert.NotNull(binding);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), binding!.LocalAddress);
    }

    [Fact]
    public void FromAdapterIPv6_SkipsLinkLocal()
    {
        var adapter = Candidate(
            new IpAddressInfo(IPAddress.Parse("fe80::abcd"), 64),
            new IpAddressInfo(IPAddress.Parse("2001:db8::1"), 64));

        var binding = NicBinding.FromAdapterIPv6(adapter);

        Assert.NotNull(binding);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), binding!.LocalAddress);
    }

    [Fact]
    public void FromAdapter_ReturnsNull_WhenNoUsableAddressInFamily()
    {
        var ipv4Only = Candidate(new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24));

        Assert.Null(NicBinding.FromAdapter(ipv4Only, AddressFamily.InterNetworkV6));
        Assert.Null(NicBinding.FromAdapterIPv6(ipv4Only));
    }

    [Fact]
    public void FromAdapter_ReturnsNull_WhenOnlyLinkLocalPresent()
    {
        var apipaOnly = Candidate(new IpAddressInfo(IPAddress.Parse("169.254.1.1"), 16));
        var ll6Only = Candidate(new IpAddressInfo(IPAddress.Parse("fe80::1"), 64));

        Assert.Null(NicBinding.FromAdapterIPv4(apipaOnly));
        Assert.Null(NicBinding.FromAdapterIPv6(ll6Only));
    }

    [Fact]
    public void FromAdapter_RejectsUnsupportedFamily()
    {
        var adapter = Candidate(new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24));

        Assert.Null(NicBinding.FromAdapter(adapter, AddressFamily.AppleTalk));
    }
}
