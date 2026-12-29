using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>Synthetic interfaces only: these tests do not verify real NIC MAC addresses.</summary>
public class AdapterMacAddressTests
{
    private static readonly byte[] SampleMac = { 0x00, 0x1A, 0x2B, 0x3C, 0x4D, 0xEF };

    private static PhysicalAddress Unavailable() => throw new NetworkInformationException(2);

    private static IReadOnlyList<AdapterInfo> Discover(params NetworkInterface[] nics)
        => new AdapterDiscovery(new SystemNetworkAdapterSource(() => nics)).GetAll();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnreadableMac_KeepsBothAdapters_AndTheFormatOfTheReadableOne(bool failingFirst)
    {
        var failing = new FakeNic("Failing", 11, Unavailable);
        var healthy = new FakeNic("Healthy", 12, () => new PhysicalAddress(SampleMac));

        var all = Discover(failingFirst ? [failing, healthy] : [healthy, failing]);

        Assert.Equal(2, all.Count);
        Assert.Equal(string.Empty, all.Single(a => a.Name == "Failing").Descriptor.MacAddress);
        Assert.Equal("00:1A:2B:3C:4D:EF", all.Single(a => a.Name == "Healthy").Descriptor.MacAddress);
    }

    [Fact]
    public void UnreadableMac_KeepsTheOtherValuesAndTheCandidateDecision()
    {
        var all = Discover(
            new FakeNic("Failing", 11, Unavailable),
            new FakeNic("Healthy", 12, () => new PhysicalAddress(SampleMac)));

        AdapterDescriptor d = all.Single(a => a.Name == "Failing").Descriptor;
        Assert.Equal("{Failing}", d.Id);
        Assert.Equal("Synthetic Ethernet", d.Description);
        Assert.Equal(11, d.IPv4InterfaceIndex);
        Assert.Equal(1500, d.Mtu);
        Assert.Equal(2_500_000_000, d.SpeedBitsPerSecond);
        Assert.Equal(NetworkInterfaceType.Ethernet, d.InterfaceType);
        Assert.Equal(OperationalStatus.Up, d.OperationalStatus);
        Assert.Equal(IPAddress.Parse("192.0.2.11"), Assert.Single(d.UnicastAddresses).Address);
        Assert.All(all, a => Assert.True(a.IsCandidate, a.ExclusionReason));
    }

    [Fact]
    public void UnreadableMac_IsReportedLikeAnAdapterWithoutMac()
    {
        var all = Discover(
            new FakeNic("Failing", 11, Unavailable),
            new FakeNic("NoMac", 12, () => PhysicalAddress.None));

        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(all));
        Assert.Equal(new[] { "\"\"", "\"\"" },
            doc.RootElement.EnumerateArray().Select(a => a.GetProperty("MacAddress").GetRawText()));
    }

    private sealed class FakeNic(string name, int index, Func<PhysicalAddress> mac) : NetworkInterface
    {
        public override string Id => "{" + name + "}";
        public override string Name => name;
        public override string Description => "Synthetic Ethernet";
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override long Speed => 2_500_000_000;
        public override PhysicalAddress GetPhysicalAddress() => mac();
        public override IPInterfaceProperties GetIPProperties() => new FakeProperties(index);
        public override IPInterfaceStatistics GetIPStatistics() => throw new NetworkInformationException(2);
    }

#pragma warning disable CA1416 // Platform annotations of the overridden members; nothing here calls the OS.
    private sealed class FakeProperties(int index) : IPInterfaceProperties
    {
        public override bool IsDnsEnabled => false;
        public override string DnsSuffix => string.Empty;
        public override bool IsDynamicDnsEnabled => false;
        public override UnicastIPAddressInformationCollection UnicastAddresses => new FakeUnicastCollection(index);
        public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();
        public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();
        public override IPAddressCollection DnsAddresses => new FakeAddressCollection();
        public override GatewayIPAddressInformationCollection GatewayAddresses => new FakeGatewayCollection();
        public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();
        public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
        public override IPv4InterfaceProperties GetIPv4Properties() => new FakeIPv4Properties(index);
        public override IPv6InterfaceProperties GetIPv6Properties() => throw new NetworkInformationException();
    }

    private sealed class FakeIPv4Properties(int index) : IPv4InterfaceProperties
    {
        public override int Index => index;
        public override int Mtu => 1500;
        public override bool UsesWins => false;
        public override bool IsDhcpEnabled => false;
        public override bool IsAutomaticPrivateAddressingActive => false;
        public override bool IsAutomaticPrivateAddressingEnabled => false;
        public override bool IsForwardingEnabled => false;
    }

    private sealed class FakeUnicast(int index) : UnicastIPAddressInformation
    {
        public override IPAddress Address => new(new byte[] { 192, 0, 2, (byte)index }); // TEST-NET-1
        public override int PrefixLength => 24;
        public override IPAddress IPv4Mask => throw new NotSupportedException();
        public override bool IsDnsEligible => false;
        public override bool IsTransient => false;
        public override long AddressPreferredLifetime => 0;
        public override long AddressValidLifetime => 0;
        public override long DhcpLeaseLifetime => 0;
        public override DuplicateAddressDetectionState DuplicateAddressDetectionState => DuplicateAddressDetectionState.Preferred;
        public override PrefixOrigin PrefixOrigin => PrefixOrigin.Manual;
        public override SuffixOrigin SuffixOrigin => SuffixOrigin.Manual;
    }
#pragma warning restore CA1416

    private sealed class FakeUnicastCollection(int index) : UnicastIPAddressInformationCollection
    {
        public override IEnumerator<UnicastIPAddressInformation> GetEnumerator()
        {
            yield return new FakeUnicast(index);
        }
    }

    private sealed class FakeGatewayCollection : GatewayIPAddressInformationCollection
    {
        public override IEnumerator<GatewayIPAddressInformation> GetEnumerator()
            => Enumerable.Empty<GatewayIPAddressInformation>().GetEnumerator();
    }

    private sealed class FakeAddressCollection : IPAddressCollection
    {
        public override IEnumerator<IPAddress> GetEnumerator() => Enumerable.Empty<IPAddress>().GetEnumerator();
    }
}
