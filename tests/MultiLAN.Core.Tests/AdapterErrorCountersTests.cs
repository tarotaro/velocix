using System.Net.NetworkInformation;
using System.Text.Json;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>Synthetic interfaces only: these tests do not verify real NIC counter values.</summary>
public class AdapterErrorCountersTests
{
    private static readonly string[] Fields = { "ReceiveErrors", "ReceiveDiscards", "TransmitErrors", "TransmitDiscards" };

    private static IReadOnlyList<AdapterInfo> Discover(params NetworkInterface[] nics)
        => new AdapterDiscovery(new SystemNetworkAdapterSource(() => nics)).GetAll();

    private static long?[] Values(AdapterErrorCounters c)
        => new[] { c.ReceiveErrors, c.ReceiveDiscards, c.TransmitErrors, c.TransmitDiscards };

    [Fact]
    public void Counters_AreMappedToTheirOwnAdapterAndDirection()
    {
        var all = Discover(
            new FakeNic("A", () => new FakeStats(1, 2, 3, 4)),
            new FakeNic("B", () => new FakeStats(10, 20, 30, 40)));

        Assert.Equal(new long?[] { 1, 2, 3, 4 }, Values(all.Single(a => a.Name == "A").Descriptor.ErrorCounters));
        Assert.Equal(new long?[] { 10, 20, 30, 40 }, Values(all.Single(a => a.Name == "B").Descriptor.ErrorCounters));
    }

    [Fact]
    public void FailedAdapter_IsUnknown_AndDoesNotAffectOthersOrClassification()
    {
        var all = Discover(
            new FakeNic("A", () => throw new NetworkInformationException(2)),
            new FakeNic("B", () => new FakeStats(0, 0, 0, 0)));

        Assert.Equal(new[] { "A", "B" }, all.Select(a => a.Name));
        Assert.Equal(new long?[] { null, null, null, null }, Values(all[0].Descriptor.ErrorCounters));
        Assert.Equal(new long?[] { 0, 0, 0, 0 }, Values(all[1].Descriptor.ErrorCounters));
        Assert.Null(all[0].Descriptor.ReceiveBytes); // failed snapshot: unknown, not 0
        Assert.Null(all[0].Descriptor.TransmitBytes);
        Assert.Equal(101L, all[1].Descriptor.ReceiveBytes);
        Assert.Equal(102L, all[1].Descriptor.TransmitBytes);
        Assert.Equal(all[1].IsCandidate, all[0].IsCandidate);
        Assert.Equal(all[1].ExclusionReason, all[0].ExclusionReason);
    }

    [Fact]
    public void SingleUnavailableCounter_LeavesTheOthersMeasured()
    {
        var all = Discover(
            new FakeNic("Unsupported", () => new FakeStats(5, 0, 7, null)),
            new FakeNic("Overflow", () => new FakeStats(-1, 6, 0, long.MaxValue)));

        Assert.Equal(new long?[] { 5, 0, 7, null }, Values(all[0].Descriptor.ErrorCounters));
        Assert.Equal(new long?[] { null, 6, 0, long.MaxValue }, Values(all[1].Descriptor.ErrorCounters));
    }

    [Fact]
    public void Json_DistinguishesValueZeroAndUnknownPerAdapter()
    {
        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(Discover(
            new FakeNic("A", () => new FakeStats(1, 0, 3, null)),
            new FakeNic("B", () => throw new NetworkInformationException(2)))));

        Assert.Equal(new[] { "1", "0", "3", "null" }, Fields.Select(f => doc.RootElement[0].GetProperty(f).GetRawText()));
        Assert.Equal(new[] { "null", "null", "null", "null" }, Fields.Select(f => doc.RootElement[1].GetProperty(f).GetRawText()));
    }

    [Fact]
    public void Csv_AppendsCountersAfterHistoricalColumns_AndLeavesUnknownEmpty()
    {
        string[] lines = OutputFormatter.AdaptersToCsv(Discover(
                new FakeNic("A", () => new FakeStats(1, 0, 3, null)),
                new FakeNic("B", () => throw new NetworkInformationException(2))))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

        Assert.Equal("Name,Description,IPv4Index,IPv6Index,Type,Status,LinkSpeedBps,Mtu,Mac,IsCandidate,IsVirtual,IPv4,ExclusionReason,"
            + string.Join(",", Fields) + ",ReceivePackets,TransmitPackets,IPv4Mtu,IPv6Mtu,NetLuid,IPv4Prefixes,IPv6Prefixes,ReceiveBytes,TransmitBytes,HardwareInterface", lines[0]);
        Assert.Equal(new[] { "1", "0", "3", "", "211", "213" }, lines[1].Split(',')[13..19]);
        Assert.All(lines[2].Split(',')[13..19], value => Assert.Empty(value));
        // The byte columns trail the row: measured values for A, empty for the failed snapshot of B.
        Assert.Equal(new[] { "101", "102" }, lines[1].Split(',')[24..26]);
        Assert.All(lines[2].Split(',')[24..26], value => Assert.Empty(value));
        int columns = lines[0].Split(',').Length;
        Assert.All(lines, l => Assert.Equal(columns, l.Split(',').Length)); // no quoted commas in this data
    }

    [Theory]
    [InlineData(0L, 0L, "0")]
    [InlineData(5L, 3L, "8")]
    [InlineData(null, 3L, "null")]
    [InlineData(-1L, 3L, "null")]
    [InlineData(long.MaxValue, 1L, "null")]
    public void Json_PacketTotalsAreIndependent(long? unicast, long nonUnicast, string expected)
    {
        using var doc = JsonDocument.Parse(OutputFormatter.AdaptersToJson(Discover(
            new FakeNic("A", () => new FakeStats(1, 2, 3, 4, unicast, nonUnicast)),
            new FakeNic("B", () => throw new NetworkInformationException()))));

        Assert.Equal("211", doc.RootElement[0].GetProperty("ReceivePackets").GetRawText());
        Assert.Equal(expected, doc.RootElement[0].GetProperty("TransmitPackets").GetRawText());
        Assert.Equal("3", doc.RootElement[0].GetProperty("TransmitErrors").GetRawText());
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("ReceivePackets").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement[1].GetProperty("TransmitPackets").ValueKind);
    }

    [Fact]
    public void ByteCounters_AreMappedToTheirOwnAdapterAndDirection()
    {
        var all = Discover(
            new FakeNic("A", () => new FakeStats(0, 0, 0, 0, rxBytes: 1000, txBytes: 2000)),
            new FakeNic("B", () => new FakeStats(0, 0, 0, 0, rxBytes: 3000, txBytes: 4000)));

        AdapterDescriptor a = all.Single(x => x.Name == "A").Descriptor;
        AdapterDescriptor b = all.Single(x => x.Name == "B").Descriptor;
        Assert.Equal(new long?[] { 1000, 2000 }, new long?[] { a.ReceiveBytes, a.TransmitBytes });
        Assert.Equal(new long?[] { 3000, 4000 }, new long?[] { b.ReceiveBytes, b.TransmitBytes });
    }

    [Fact]
    public void ByteCounters_DistinguishZeroMissingAndValuesBeyond32Bits()
    {
        var all = Discover(
            new FakeNic("Zero", () => new FakeStats(0, 0, 0, 0, rxBytes: 0, txBytes: 0)),
            new FakeNic("RxUnknown", () => new FakeStats(0, 0, 0, 0, rxBytes: null, txBytes: 7)),
            new FakeNic("Wide", () => new FakeStats(0, 0, 0, 0, rxBytes: 5_000_000_000, txBytes: long.MaxValue)));

        // A written 0 is a measurement and stays 0; it is never confused with unknown.
        Assert.Equal(new long?[] { 0, 0 }, new long?[] { all[0].Descriptor.ReceiveBytes, all[0].Descriptor.TransmitBytes });
        // A one-direction failure loses only that direction; the other stays measured and the NIC is still listed.
        Assert.Equal(new long?[] { null, 7 }, new long?[] { all[1].Descriptor.ReceiveBytes, all[1].Descriptor.TransmitBytes });
        // Cumulative byte counts exceed 32 bits on any busy NIC: full 64-bit precision must survive.
        Assert.Equal(new long?[] { 5_000_000_000, long.MaxValue }, new long?[] { all[2].Descriptor.ReceiveBytes, all[2].Descriptor.TransmitBytes });
        Assert.Equal(new[] { "Zero", "RxUnknown", "Wide" }, all.Select(a => a.Name));
    }

    private sealed class FakeNic(string name, Func<IPInterfaceStatistics> stats) : NetworkInterface
    {
        public override string Id => "{" + name + "}";
        public override string Name => name;
        public override string Description => "Synthetic Ethernet";
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override OperationalStatus OperationalStatus => OperationalStatus.Up;
        public override long Speed => 2_500_000_000;
        public override PhysicalAddress GetPhysicalAddress() => new(new byte[] { 0, 1, 2, 3, 4, 5 });
        public override IPInterfaceProperties GetIPProperties() => throw new NetworkInformationException();
        public override IPInterfaceStatistics GetIPStatistics() => stats();
    }

    /// <summary>A null value models a counter the OS does not publish; the getters then throw, as the OS does.</summary>
    private sealed class FakeStats(long rxErrors, long rxDiscards, long txErrors, long? txDiscards, long? txUnicast = 108, long txNonUnicast = 105, long? rxBytes = 101, long? txBytes = 102) : IPInterfaceStatistics
    {
        public override long IncomingPacketsWithErrors => rxErrors;
        public override long IncomingPacketsDiscarded => rxDiscards;
        public override long OutgoingPacketsWithErrors => txErrors;
        public override long OutgoingPacketsDiscarded => txDiscards ?? throw new PlatformNotSupportedException();
        public override long BytesReceived => rxBytes ?? throw new PlatformNotSupportedException();
        public override long BytesSent => txBytes ?? throw new PlatformNotSupportedException();
        public override long IncomingUnknownProtocolPackets => 103;
        public override long NonUnicastPacketsReceived => 104;
        public override long NonUnicastPacketsSent => txNonUnicast;
        public override long OutputQueueLength => 106;
        public override long UnicastPacketsReceived => 107;
        public override long UnicastPacketsSent => txUnicast ?? throw new PlatformNotSupportedException();
    }
}
