using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MultiLAN.Core.Detection;

internal static class WindowsIpInterfaceMtu
{
    // Windows SDK netioapi.h: MIB_IPINTERFACE_ROW. Reserve the complete output
    // row; only the two input keys and NlMtu are accessed. InterfaceLuid stays zero.
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    private struct IpInterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(16)] public uint InterfaceIndex;
        [FieldOffset(152)] public uint NlMtu;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceEntry(ref IpInterfaceRow row);

    internal static uint? Read(AddressFamily family, int index)
    {
        var row = new IpInterfaceRow { Family = (ushort)family, InterfaceIndex = (uint)index };
        return GetIpInterfaceEntry(ref row) == 0 ? row.NlMtu : null;
    }
}
