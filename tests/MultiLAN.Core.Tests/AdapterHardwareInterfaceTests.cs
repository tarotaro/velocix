using System.Net.NetworkInformation;
using System.Text.Json;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Synthetic interfaces only: the flag plumbing (family fallback order, per-adapter
/// isolation, JSON/CSV output) is verified against fake readers. The real GetIfEntry2
/// path runs only on Windows, over loopback, and says nothing about physical NICs.
/// </summary>
public sealed class AdapterHardwareInterfaceTests
{
    [Theory]
    [InlineData(11, 22, true, null, new[] { 11 }, true)]
    [InlineData(11, 22, false, null, new[] { 11 }, false)] // false is a valid answer: no fallback
    [InlineData(11, 22, null, false, new[] { 11, 22 }, false)]
    [InlineData(0, 22, null, true, new[] { 22 }, true)]
    [InlineData(-1, 0, null, null, new int[0], null)]      // no usable index: no reads at all
    [InlineData(11, 11, null, null, new[] { 11 }, null)]   // same index both families: no retry
    [InlineData(11, 22, null, null, new[] { 11, 22 }, null)] // both families unavailable
    public void InventoryResolvesHardwareFlagWithoutChangingCandidacy(
        int ipv4Index, int ipv6Index, bool? v4Read, bool? v6Read, int[] expectedLookups, bool? expected)
    {
        var lookups = new List<int>();
        bool? Read(int index)
        {
            lookups.Add(index);
            return index == ipv4Index ? v4Read : v6Read;
        }

        var source = new SystemNetworkAdapterSource(
            () => [new FakeNic("test", ipv4Index, ipv6Index)], null, _ => null, Read);
        var discovery = new AdapterDiscovery(source, new AdapterFilterOptions { RequireUnicastAddress = false });
        var row = Assert.Single(discovery.GetAll());

        Assert.Equal(expectedLookups, lookups);
        Assert.Equal(ipv4Index, row.Descriptor.IPv4InterfaceIndex);
        Assert.Equal(ipv6Index, row.Descriptor.IPv6InterfaceIndex);
        Assert.Equal(expected, row.Descriptor.HardwareInterface);
        Assert.True(row.IsCandidate); // diagnostics only: candidacy is untouched
    }

    [Fact]
    public void ThrowingRead_LeavesOnlyThatAdapterUnavailable()
    {
        bool? Read(int index) => index == 11 ? throw new InvalidOperationException("read failed") : true;

        var source = new SystemNetworkAdapterSource(
            () => [new FakeNic("A", 11, 22), new FakeNic("B", 12, 0)], null, _ => null, Read);
        var all = new AdapterDiscovery(source, new AdapterFilterOptions { RequireUnicastAddress = false }).GetAll();

        Assert.Equal(new[] { "A", "B" }, all.Select(a => a.Name)); // enumeration itself survives
        Assert.Null(all[0].Descriptor.HardwareInterface);          // failed read: unavailable, not false
        Assert.Equal(true, all[1].Descriptor.HardwareInterface);   // sibling adapters unaffected
    }

    [Fact]
    public void Output_PublishesTrueFalseAndMissing_AppendedLast()
    {
        var source = new SystemNetworkAdapterSource(
            () =>
            [
                new FakeNic("Physical", 11, 0),
                new FakeNic("Virtual", 12, 0),
                new FakeNic("Unknown", 0, 0),
            ],
            null, _ => null,
            index => index switch { 11 => true, 12 => false, _ => null });
        var adapters = new AdapterDiscovery(source, new AdapterFilterOptions { RequireUnicastAddress = false }).GetAll();

        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(adapters));
        Assert.Equal(new[] { "true", "false", "null" },
            new[] { 0, 1, 2 }.Select(i => doc.RootElement[i].GetProperty("HardwareInterface").GetRawText()));
        Assert.All(doc.RootElement.EnumerateArray(), row =>
            Assert.Equal("HardwareInterface", row.EnumerateObject().Last().Name)); // strictly last

        string[] lines = OutputFormatter.AdaptersToCsv(adapters)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("HardwareInterface", lines[0].Split(',')[^1]); // header column appended last
        Assert.Equal(new[] { "true", "false", "" },
            new[] { 1, 2, 3 }.Select(i => lines[i].Split(',')[^1])); // missing stays an empty cell
    }

    /// <summary>
    /// The real GetIfEntry2 over loopback. On Windows this checks the P/Invoke signature and
    /// the MIB_IF_ROW2 layout against the OS (loopback is never physical hardware, and a
    /// bogus index must fail rather than return a value); it says nothing about physical NICs.
    /// Elsewhere it checks the unsupported path.
    /// </summary>
    [Fact]
    public void RealApi_GetIfEntry2_OverLoopback()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(WindowsHardwareInterface.Read(1)); // unsupported platform: no native call
            Assert.Null(WindowsHardwareInterface.Read(0)); // invalid index: no native call
            return;
        }

        int loopback = NetworkInterface.GetAllNetworkInterfaces()
            .Single(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .GetIPProperties().GetIPv4Properties().Index;

        Assert.Equal(false, WindowsHardwareInterface.Read(loopback));
        Assert.Null(WindowsHardwareInterface.Read(int.MaxValue)); // ERROR_INVALID_INDEX -> unavailable
    }

    private sealed class FakeNic(string name, int ipv4Index, int ipv6Index) : NetworkInterface
    {
        public override string Id => name;
        public override string Name => name;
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