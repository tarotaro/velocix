using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MultiLAN.Core.Models;

namespace MultiLAN.Core.Detection;

/// <summary>
/// Live adapter source backed by <see cref="NetworkInterface.GetAllNetworkInterfaces"/>.
/// Reads name/description/ifIndex/type/status/speed/MTU/MAC and the unicast,
/// gateway and DNS addresses, plus the cumulative error/discard counters. No values are hardcoded; everything is read at runtime.
/// </summary>
public sealed class SystemNetworkAdapterSource : INetworkAdapterSource
{
    private readonly Func<IEnumerable<NetworkInterface>> _enumerate;
    private readonly Func<AddressFamily, int, uint?>? _readIpMtu;
    private readonly Func<int, ulong?> _resolveLuid;
    private readonly Func<int, bool?> _readHardwareInterface;

    public SystemNetworkAdapterSource() : this(NetworkInterface.GetAllNetworkInterfaces) { }

    /// <summary>Test seam: supplies the interfaces instead of the live OS enumeration.</summary>
    internal SystemNetworkAdapterSource(Func<IEnumerable<NetworkInterface>> enumerate)
        : this(enumerate, OperatingSystem.IsWindows() ? WindowsIpInterfaceMtu.Read : null) { }

    internal SystemNetworkAdapterSource(Func<IEnumerable<NetworkInterface>> enumerate,
        Func<AddressFamily, int, uint?>? readIpMtu)
        : this(enumerate, readIpMtu, InterfaceLuidResolver.Resolve) { }

    internal SystemNetworkAdapterSource(Func<IEnumerable<NetworkInterface>> enumerate,
        Func<AddressFamily, int, uint?>? readIpMtu, Func<int, ulong?> resolveLuid)
        : this(enumerate, readIpMtu, resolveLuid, WindowsHardwareInterface.Read) { }

    /// <summary>Test seam: supplies the hardware-interface reader instead of the live OS read.</summary>
    internal SystemNetworkAdapterSource(Func<IEnumerable<NetworkInterface>> enumerate,
        Func<AddressFamily, int, uint?>? readIpMtu, Func<int, ulong?> resolveLuid,
        Func<int, bool?> readHardwareInterface)
    {
        _enumerate = enumerate;
        _readIpMtu = readIpMtu;
        _resolveLuid = resolveLuid;
        _readHardwareInterface = readHardwareInterface;
    }

    public IReadOnlyList<AdapterDescriptor> GetAdapters()
    {
        var result = new List<AdapterDescriptor>();

        foreach (NetworkInterface nic in _enumerate())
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
            int? managedMtu4 = null, managedMtu6 = null;
            var unicast = new List<IpAddressInfo>();
            var gateways = new List<IPAddress>();
            var dns = new List<IPAddress>();

            if (props is not null)
            {
                try
                {
                    var p4 = props.GetIPv4Properties();
                    ipv4Index = p4.Index;
                    managedMtu4 = p4.Mtu;
                }
                catch { /* IPv4 properties unavailable */ }
                try
                {
                    var p6 = props.GetIPv6Properties();
                    ipv6Index = p6.Index;
                    managedMtu6 = p6.Mtu;
                }
                catch { /* IPv6 properties unavailable */ }

                foreach (var ua in props.UnicastAddresses)
                    unicast.Add(new IpAddressInfo(ua.Address, ua.PrefixLength));
                foreach (var gw in props.GatewayAddresses)
                    gateways.Add(gw.Address);
                foreach (var d in props.DnsAddresses)
                    dns.Add(d);
            }

            long speed;
            try { speed = nic.Speed; } catch { speed = -1; }

            var (errors, received, sent, receivedBytes, sentBytes) = ReadCounters(nic);
            result.Add(new AdapterDescriptor
            {
                Id = nic.Id,
                Name = nic.Name,
                Description = nic.Description,
                IPv4InterfaceIndex = ipv4Index,
                IPv6InterfaceIndex = ipv6Index,
                NetLuid = ReadLuid(ipv4Index, ipv6Index),
                HardwareInterface = ReadHardwareInterface(ipv4Index, ipv6Index),
                InterfaceType = nic.NetworkInterfaceType,
                OperationalStatus = nic.OperationalStatus,
                SpeedBitsPerSecond = speed,
                Mtu = managedMtu4 is not null and not 0 ? managedMtu4.Value : managedMtu6.GetValueOrDefault(),
                IPv4Mtu = ReadFamilyMtu(AddressFamily.InterNetwork, ipv4Index, managedMtu4),
                IPv6Mtu = ReadFamilyMtu(AddressFamily.InterNetworkV6, ipv6Index, managedMtu6),
                MacAddress = ReadMac(nic),
                IsReceiveOnly = false, // not derivable portably via NetworkInterface
                ErrorCounters = errors,
                ReceivePackets = received,
                TransmitPackets = sent,
                ReceiveBytes = receivedBytes,
                TransmitBytes = sentBytes,
                UnicastAddresses = unicast,
                GatewayAddresses = gateways,
                DnsAddresses = dns,
            });
        }

        return result;
    }

    private ulong? ReadLuid(int ipv4Index, int ipv6Index)
    {
        // Either family can identify the adapter. Avoid retrying the same index.
        ulong? luid = ipv4Index > 0 ? _resolveLuid(ipv4Index) : null;
        return luid ?? (ipv6Index > 0 && ipv6Index != ipv4Index ? _resolveLuid(ipv6Index) : null);
    }

    /// <summary>
    /// Reads the physical-hardware flag for one adapter. Never throws: a failed read leaves
    /// only this value null, so it cannot affect enumeration of this or any other adapter.
    /// </summary>
    private bool? ReadHardwareInterface(int ipv4Index, int ipv6Index)
    {
        // Either family can identify the adapter. Avoid retrying the same index. A false
        // answer is a valid result, so only null (unavailable) falls through to the other
        // family; a read that throws is treated as unavailable rather than retried.
        try
        {
            bool? value = ipv4Index > 0 ? _readHardwareInterface(ipv4Index) : null;
            return value ?? (ipv6Index > 0 && ipv6Index != ipv4Index ? _readHardwareInterface(ipv6Index) : null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private uint? ReadFamilyMtu(AddressFamily family, int index, int? managedMtu)
    {
        // Windows managed properties share an adapter-level MTU. Only an IP row
        // can supply the family-specific value, even if the managed read succeeded.
        if (_readIpMtu is null) return unchecked((uint?)managedMtu);
        return index > 0 ? _readIpMtu(family, index) : null;
    }

    /// <summary>
    /// Reads the counters of one adapter (GetIfEntry2 on Windows; no elevation needed). Never
    /// throws: a failure leaves only the affected values null, so it cannot affect enumeration.
    /// </summary>
    private static (AdapterErrorCounters Errors, long? Received, long? Sent, long? ReceivedBytes, long? SentBytes)
        ReadCounters(NetworkInterface nic)
    {
        IPInterfaceStatistics stats;
        try { stats = nic.GetIPStatistics(); }
        catch (Exception) { return (AdapterErrorCounters.Unknown, null, null, null, null); }

        var errors = new AdapterErrorCounters
        {
            ReceiveErrors = ReadCounter(() => stats.IncomingPacketsWithErrors),
            ReceiveDiscards = ReadCounter(() => stats.IncomingPacketsDiscarded),
            TransmitErrors = ReadCounter(() => stats.OutgoingPacketsWithErrors),
#pragma warning disable CA1416 // Not published on macOS: throws there, which ReadCounter reports as unknown.
            TransmitDiscards = ReadCounter(() => stats.OutgoingPacketsDiscarded),
#pragma warning restore CA1416
        };

        long? receivedPackets = ReadCounter(() => TotalPackets(stats.UnicastPacketsReceived, stats.NonUnicastPacketsReceived));
        long? sentPackets;
#pragma warning disable CA1416 // Linux can omit non-unicast TX. ReadCounter then reports the total as unknown.
        sentPackets = ReadCounter(() => TotalPackets(stats.UnicastPacketsSent, stats.NonUnicastPacketsSent));
#pragma warning restore CA1416
        // BytesReceived / BytesSent carry no platform restriction; a per-direction failure
        // still leaves only that direction null (ReadCounter), never the whole snapshot.
        long? receivedBytes = ReadCounter(() => stats.BytesReceived);
        long? sentBytes = ReadCounter(() => stats.BytesSent);
        return (errors, receivedPackets, sentPackets, receivedBytes, sentBytes);
    }

    private static long TotalPackets(long unicast, long nonUnicast)
        => unicast < 0 || nonUnicast < 0 ? -1 : checked(unicast + nonUnicast);

    private static long? ReadCounter(Func<long> read)
    {
        try
        {
            // .NET casts the OS's unsigned 64-bit counter to long; a negative value is not a count.
            long value = read();
            return value >= 0 ? value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Never throws: an unreadable MAC is empty, like that of an adapter without one.</summary>
    private static string ReadMac(NetworkInterface nic)
    {
        try { return FormatMac(nic.GetPhysicalAddress()); }
        catch (Exception) { return string.Empty; }
    }

    private static string FormatMac(PhysicalAddress mac)
    {
        byte[] bytes = mac.GetAddressBytes();
        return bytes.Length == 0 ? string.Empty : string.Join(":", bytes.Select(b => b.ToString("X2")));
    }
}
