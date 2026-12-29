using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class AdapterLuidTests
{
    private const ulong Luid = 0xfedcba9876543210;

    [Theory]
    [InlineData(11, 22, 11, new[] { 11 })]
    [InlineData(0, 22, 22, new[] { 22 })]
    [InlineData(11, 22, 22, new[] { 11, 22 })]
    [InlineData(11, 22, null, new[] { 11, 22 })]
    [InlineData(11, 11, null, new[] { 11 })]
    [InlineData(-1, 0, null, new int[0])]
    public void InventoryResolvesDistinctUsableIndicesWithoutChangingCandidacy(
        int ipv4Index, int ipv6Index, int? resolvingIndex, int[] expectedLookups)
    {
        var lookups = new List<int>();
        ulong? Resolve(int index)
        {
            lookups.Add(index);
            return index == resolvingIndex ? Luid : null;
        }

        var source = new SystemNetworkAdapterSource(() => [new FakeNic(ipv4Index, ipv6Index)], null, Resolve);
        var discovery = new AdapterDiscovery(source, new AdapterFilterOptions { RequireUnicastAddress = false });
        var row = Assert.Single(discovery.GetAll());

        Assert.Equal(expectedLookups, lookups);
        Assert.Equal(ipv4Index, row.Descriptor.IPv4InterfaceIndex);
        Assert.Equal(ipv6Index, row.Descriptor.IPv6InterfaceIndex);
        Assert.Equal(resolvingIndex.HasValue ? Luid : (ulong?)null, row.Descriptor.NetLuid);
        Assert.True(row.IsCandidate);
    }

    private sealed class FakeNic(int ipv4Index, int ipv6Index) : NetworkInterface
    {
        public override string Id => "test";
        public override string Name => "test";
        public override string Description => "Synthetic Ethernet";
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override long Speed => 2_500_000_000;
        public override PhysicalAddress GetPhysicalAddress() => PhysicalAddress.None;
        public override IPInterfaceProperties GetIPProperties() => new FakeProperties(ipv4Index, ipv6Index);
        public override IPInterfaceStatistics GetIPStatistics() => throw new NotSupportedException();
    }

#pragma warning disable CA1416 // The fake properties do not call the OS.
    private sealed class FakeProperties(int ipv4Index, int ipv6Index) : IPInterfaceProperties
    {
        public override bool IsDnsEnabled => false;
        public override string DnsSuffix => string.Empty;
        public override bool IsDynamicDnsEnabled => false;
        public override UnicastIPAddressInformationCollection UnicastAddresses => new EmptyUnicast();
        public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();
        public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();
        public override IPAddressCollection DnsAddresses => new EmptyAddresses();
        public override GatewayIPAddressInformationCollection GatewayAddresses => new EmptyGateways();
        public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();
        public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
        public override IPv4InterfaceProperties GetIPv4Properties() => new FakeV4(ipv4Index);
        public override IPv6InterfaceProperties GetIPv6Properties() => new FakeV6(ipv6Index);
    }

    private sealed class FakeV4(int index) : IPv4InterfaceProperties
    {
        public override int Index => index;
        public override int Mtu => 1500;
        public override bool UsesWins => false;
        public override bool IsDhcpEnabled => false;
        public override bool IsAutomaticPrivateAddressingActive => false;
        public override bool IsAutomaticPrivateAddressingEnabled => false;
        public override bool IsForwardingEnabled => false;
    }

    private sealed class FakeV6(int index) : IPv6InterfaceProperties
    {
        public override int Index => index;
        public override int Mtu => 1500;
    }
#pragma warning restore CA1416

    private sealed class EmptyUnicast : UnicastIPAddressInformationCollection { }
    private sealed class EmptyGateways : GatewayIPAddressInformationCollection { }
    private sealed class EmptyAddresses : IPAddressCollection
    {
        public override IEnumerator<System.Net.IPAddress> GetEnumerator() =>
            Enumerable.Empty<System.Net.IPAddress>().GetEnumerator();
    }
}
