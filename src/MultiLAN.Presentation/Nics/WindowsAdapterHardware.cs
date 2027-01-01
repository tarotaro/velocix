using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using MultiLAN.Core.Models;

namespace MultiLAN.Presentation.Nics;

/// <summary>
/// What Windows reports about one adapter, for the detected wired LAN count only. Null means
/// unknown, and an unknown value never excludes an adapter.
/// </summary>
/// <param name="IsHardware">MIB_IF_ROW2.HardwareInterface.</param>
/// <param name="IsFilter">MIB_IF_ROW2.FilterInterface: a filter layered on an adapter, not an adapter.</param>
/// <param name="IsDevicePresent">Whether a device in the machine backs the adapter. Read only
/// for a NotPresent hardware adapter.</param>
public readonly record struct AdapterHardwareFacts(bool? IsHardware, bool? IsFilter, bool? IsDevicePresent);

/// <summary>
/// Reads <see cref="AdapterHardwareFacts"/> by adapter GUID, without elevation. Core's
/// AdapterDescriptor.HardwareInterface is read by interface index, which .NET does not supply for
/// filters and NotPresent adapters. It is part of the CLI output, so it is left as it is.
/// </summary>
public static class WindowsAdapterHardware
{
    public static AdapterHardwareFacts Read(AdapterDescriptor adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (!OperatingSystem.IsWindows() || !Guid.TryParse(adapter.Id, out Guid id))
            return default;

        try
        {
            if (ConvertInterfaceGuidToLuid(in id, out ulong luid) != 0)
                return default;
            var row = new IfRow2 { InterfaceLuid = luid };
            if (GetIfEntry2(ref row) != 0)
                return default;

            bool hardware = (row.InterfaceAndOperStatusFlags & 1) != 0;
            bool filter = (row.InterfaceAndOperStatusFlags & 2) != 0;
            bool? present = hardware && adapter.OperationalStatus == OperationalStatus.NotPresent
                ? IsDevicePresent(id)
                : null;
            return new AdapterHardwareFacts(hardware, filter, present);
        }
        catch (Exception)
        {
            return default; // The inventory must survive a failed read.
        }
    }

    /// <summary>
    /// Looks for the adapter among the network devices currently in the machine. Disabled devices
    /// and devices with a driver problem are included; removed ones are not.
    /// </summary>
    /// <returns>False only when every present network device was identified and none matches;
    /// null when the list is incomplete.</returns>
    [SupportedOSPlatform("windows")]
    public static bool? IsDevicePresent(Guid adapterId)
    {
        const uint PresentDevicesOfClass = 0x100 | 0x200; // CM_GETIDLIST_FILTER_PRESENT | _CLASS
        if (CM_Get_Device_ID_List_SizeW(out uint length, NetworkClass, PresentDevicesOfClass) != 0)
            return null;
        var ids = new char[length];
        if (CM_Get_Device_ID_ListW(NetworkClass, ids, length, PresentDevicesOfClass) != 0)
            return null;

        bool complete = true;
        foreach (string device in new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            Guid? candidate = ReadAdapterId(device);
            if (candidate == adapterId)
                return true;
            complete &= candidate is not null;
        }
        return complete ? false : null;
    }

    [SupportedOSPlatform("windows")]
    private static Guid? ReadAdapterId(string device)
    {
        const uint DriverKeyName = 0xA; // CM_DRP_DRIVER: "{class GUID}\0003"
        if (CM_Locate_DevNodeW(out uint node, device, 0) != 0)
            return null;
        var buffer = new char[256];
        uint bytes = (uint)buffer.Length * sizeof(char);
        if (CM_Get_DevNode_Registry_PropertyW(node, DriverKeyName, out _, buffer, ref bytes, 0) != 0)
            return null;

        string driver = new string(buffer, 0, (int)bytes / sizeof(char)).TrimEnd('\0');
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Class\" + driver);
        return Guid.TryParse(key?.GetValue("NetCfgInstanceId") as string, out Guid id) ? id : null;
    }

    private const string NetworkClass = "{4d36e972-e325-11ce-bfc1-08002be10318}"; // GUID_DEVCLASS_NET

    // netioapi.h MIB_IF_ROW2, x64 layout: see Core's WindowsHardwareInterface. The LUID is the
    // input key; the flags byte holds HardwareInterface (bit 0) and FilterInterface (bit 1).
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct IfRow2
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(1152)] public byte InterfaceAndOperStatusFlags;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid interfaceGuid, out ulong interfaceLuid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref IfRow2 row);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(
        uint node, uint property, out uint type, [Out] char[] buffer, ref uint bytes, uint flags);
}
