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
            + string.Join(",", Fields) + ",ReceivePackets,TransmitPackets,IPv4Mtu,IPv6Mtu,NetLuid,IPv4Prefixes,IPv6Prefixes", lines[0]);
        Assert.Equal(new[] { "1", "0", "3", "", "211", "213" }, lines[1].Split(',')[13..19]);
        Assert.All(lines[2].Split(',')[13..19], value => Assert.Empty(value));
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

    /// <summary>A null transmit-discard value models a counter the OS does not publish.</summary>
    private sealed class FakeStats(long rxErrors, long rxDiscards, long txErrors, long? txDiscards, long? txUnicast = 108, long txNonUnicast = 105) : IPInterfaceStatistics
    {
        public override long IncomingPacketsWithErrors => rxErrors;
        public override long IncomingPacketsDiscarded => rxDiscards;
        public override long OutgoingPacketsWithErrors => txErrors;
        public override long OutgoingPacketsDiscarded => txDiscards ?? throw new PlatformNotSupportedException();
        public override long BytesReceived => 101;
        public override long BytesSent => 102;
        public override long IncomingUnknownProtocolPackets => 103;
        public override long NonUnicastPacketsReceived => 104;
        public override long NonUnicastPacketsSent => txNonUnicast;
        public override long OutputQueueLength => 106;
        public override long UnicastPacketsReceived => 107;
        public override long UnicastPacketsSent => txUnicast ?? throw new PlatformNotSupportedException();
    }
}
