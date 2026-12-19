using System.Net;
using System.Net.NetworkInformation;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Detection;

/// <summary>
/// Live adapter source backed by <see cref="NetworkInterface.GetAllNetworkInterfaces"/>.
/// Reads name/description/ifIndex/type/status/speed/MTU/MAC and the unicast,
/// gateway and DNS addresses. No values are hardcoded; everything is read at runtime.
/// </summary>
public sealed class SystemNetworkAdapterSource : INetworkAdapterSource
{
    public IReadOnlyList<AdapterDescriptor> GetAdapters()
    {
        var result = new List<AdapterDescriptor>();

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch (Exception)
            {
                // Some adapters (e.g. certain tunnel/down adapters) cannot report IP properties.
                props = null!;
            }

            int ipv4Index = 0, ipv6Index = 0;
            int mtu = 0;
            var unicast = new List<IpAddressInfo>();
            var gateways = new List<IPAddress>();
            var dns = new List<IPAddress>();

            if (props is not null)
            {
                try { var p4 = props.GetIPv4Properties(); ipv4Index = p4.Index; mtu = p4.Mtu; } catch { /* no IPv4 */ }
                try { var p6 = props.GetIPv6Properties(); ipv6Index = p6.Index; if (mtu == 0) mtu = p6.Mtu; } catch { /* no IPv6 */ }

                foreach (var ua in props.UnicastAddresses)
                    unicast.Add(new IpAddressInfo(ua.Address, ua.PrefixLength));
                foreach (var gw in props.GatewayAddresses)
                    gateways.Add(gw.Address);
                foreach (var d in props.DnsAddresses)
                    dns.Add(d);
            }

            long speed;
            try { speed = nic.Speed; } catch { speed = -1; }

            result.Add(new AdapterDescriptor
            {
                Id = nic.Id,
                Name = nic.Name,
                Description = nic.Description,
                IPv4InterfaceIndex = ipv4Index,
                IPv6InterfaceIndex = ipv6Index,
                InterfaceType = nic.NetworkInterfaceType,
                OperationalStatus = nic.OperationalStatus,
                SpeedBitsPerSecond = speed,
                Mtu = mtu,
                MacAddress = FormatMac(nic.GetPhysicalAddress()),
                IsReceiveOnly = false, // not derivable portably via NetworkInterface
                UnicastAddresses = unicast,
                GatewayAddresses = gateways,
                DnsAddresses = dns,
            });
        }

        return result;
    }

    private static string FormatMac(PhysicalAddress mac)
    {
        byte[] bytes = mac.GetAddressBytes();
        return bytes.Length == 0 ? string.Empty : string.Join(":", bytes.Select(b => b.ToString("X2")));
    }
}
