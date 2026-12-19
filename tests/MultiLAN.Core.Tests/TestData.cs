using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Tests;

internal static class TestData
{
    public static AdapterDescriptor Adapter(
        string name,
        string description,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet,
        OperationalStatus status = OperationalStatus.Up,
        int ipv4Index = 10,
        string? ipv4 = "192.168.1.10",
        long speed = 2_500_000_000)
    {
        var unicast = new List<IpAddressInfo>();
        if (ipv4 is not null) unicast.Add(new IpAddressInfo(IPAddress.Parse(ipv4), 24));
        return new AdapterDescriptor
        {
            Id = "{" + name + "}",
            Name = name,
            Description = description,
            IPv4InterfaceIndex = ipv4Index,
            IPv6InterfaceIndex = ipv4Index + 100,
            InterfaceType = type,
            OperationalStatus = status,
            SpeedBitsPerSecond = speed,
            Mtu = 1500,
            MacAddress = "00:11:22:33:44:55",
            UnicastAddresses = unicast,
        };
    }
}
