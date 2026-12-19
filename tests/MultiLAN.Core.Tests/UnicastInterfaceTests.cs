using System.Net;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

public class UnicastInterfaceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(0x01020304)]
    public void IPv4_UsesNetworkByteOrder(int ifIndex)
    {
        // IP_UNICAST_IF expects the ifIndex in network byte order (htonl).
        Assert.Equal(IPAddress.HostToNetworkOrder(ifIndex), UnicastInterface.IPv4OptionValue(ifIndex));
    }

    [Fact]
    public void IPv4_NetworkOrder_HasKnownBytePattern()
    {
        // ifIndex 1 -> network byte order 0x01000000 on little-endian hosts.
        int value = UnicastInterface.IPv4OptionValue(1);
        byte[] bytes = BitConverter.GetBytes(value);
        if (BitConverter.IsLittleEndian)
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, bytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(0x01020304)]
    public void IPv6_UsesHostByteOrder(int ifIndex)
    {
        // IPV6_UNICAST_IF expects the ifIndex in host byte order (unchanged).
        Assert.Equal(ifIndex, UnicastInterface.IPv6OptionValue(ifIndex));
    }

    [Fact]
    public void OptionNameConstants_MatchWinsockValue()
    {
        Assert.Equal(31, (int)UnicastInterface.IP_UNICAST_IF);
        Assert.Equal(31, (int)UnicastInterface.IPV6_UNICAST_IF);
    }
}
