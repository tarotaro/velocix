using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MultiLAN.Core.Detection;
using System.Globalization;
using System.Text.Json;
using MultiLAN.Core.Models;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

public class AdapterMtuTests
{
    [Theory]
    [InlineData(1500, 1280, 9000, 9000)]
    [InlineData(1500, null, 9000, 9000)]
    [InlineData(null, 1280, 9000, 9000)]
    [InlineData(null, null, 9000, 9000)]
    [InlineData(0, 1280, 0, 1450)]
    [InlineData(-1, -1, -1, -1)]
    public void InventoryReadsEachIpRowAndPreservesLegacyMtu(int? v4, int? v6, int managedV4, int expected)
    {
        var calls = new List<(AddressFamily, int)>();
        uint? Read(AddressFamily family, int index)
        {
            calls.Add((family, index));
            return unchecked((uint?)(family == AddressFamily.InterNetwork ? v4 : v6));
        }

        var source = new SystemNetworkAdapterSource(() => [new FakeNic(managedV4)], Read);
        var rows = new AdapterDiscovery(source).GetAll();
        Assert.Equal(new[] { (AddressFamily.InterNetwork, 11), (AddressFamily.InterNetworkV6, 22) }, calls);
        using var json = JsonDocument.Parse(OutputFormatter.AdaptersToJson(rows));
        var row = json.RootElement[0];
        Assert.Equal(expected, row.GetProperty("Mtu").GetInt32());
        Assert.Equal(unchecked((uint?)v4), row.GetProperty("IPv4Mtu").Deserialize<uint?>());
        Assert.Equal(unchecked((uint?)v6), row.GetProperty("IPv6Mtu").Deserialize<uint?>());
        Assert.Equal(new[] { "ReceivePackets", "TransmitPackets", "IPv4Mtu", "IPv6Mtu", "NetLuid", "ReceiveBytes", "TransmitBytes", "HardwareInterface" }, row.EnumerateObject().TakeLast(8).Select(p => p.Name));

        string[] cells = OutputFormatter.AdaptersToCsv(rows).TrimEnd('\r', '\n').Split('\n')[1].Split(',');
        Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), cells[7]);
        Assert.Equal(unchecked((uint?)v4)?.ToString(CultureInfo.InvariantCulture) ?? "", cells[19]);
        Assert.Equal(unchecked((uint?)v6)?.ToString(CultureInfo.InvariantCulture) ?? "", cells[20]);
    }

    private sealed class FakeNic(int managedV4) : NetworkInterface
    {
        public override string Id => "test";
        public override string Name => "test";
        public override string Description => "Synthetic Ethernet";
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override long Speed => 2_500_000_000;
        public override PhysicalAddress GetPhysicalAddress() => PhysicalAddress.None;
        public override IPInterfaceProperties GetIPProperties() => new FakeProperties(managedV4);
        public override IPInterfaceStatistics GetIPStatistics() => throw new NetworkInformationException(2);
    }

#pragma warning disable CA1416 // Platform annotations of the overridden members; nothing here calls the OS.
    private sealed class FakeProperties(int managedV4) : IPInterfaceProperties
    {
        public override bool IsDnsEnabled => false;
        public override string DnsSuffix => string.Empty;
        public override bool IsDynamicDnsEnabled => false;
        public override UnicastIPAddressInformationCollection UnicastAddresses => new EmptyUnicast();
        public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();
        public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();
        public override IPAddressCollection DnsAddresses => new FakeAddressCollection();
        public override GatewayIPAddressInformationCollection GatewayAddresses => new FakeGatewayCollection();
        public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();
        public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
        public override IPv4InterfaceProperties GetIPv4Properties() => new FakeIPv4Properties(managedV4);
        public override IPv6InterfaceProperties GetIPv6Properties() => new FakeIPv6Properties();
    }

    private sealed class FakeIPv4Properties(int managedV4) : IPv4InterfaceProperties
    {
        public override int Index => 11;
        public override int Mtu => managedV4;
        public override bool UsesWins => false;
        public override bool IsDhcpEnabled => false;
        public override bool IsAutomaticPrivateAddressingActive => false;
        public override bool IsAutomaticPrivateAddressingEnabled => false;
        public override bool IsForwardingEnabled => false;
    }

    private sealed class FakeIPv6Properties : IPv6InterfaceProperties
    {
        public override int Index => 22;
        public override int Mtu => 1450;
    }
#pragma warning restore CA1416

    private sealed class EmptyUnicast : UnicastIPAddressInformationCollection { }
    private sealed class FakeGatewayCollection : GatewayIPAddressInformationCollection { }
    private sealed class FakeAddressCollection : IPAddressCollection
    {
        public override IEnumerator<IPAddress> GetEnumerator() => Enumerable.Empty<IPAddress>().GetEnumerator();
    }
}
