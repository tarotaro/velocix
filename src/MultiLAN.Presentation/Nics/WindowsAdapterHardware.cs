using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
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
            return Read(id, adapter.OperationalStatus);
        }
        catch (Exception)
        {
            return default; // The inventory must survive a failed read.
        }
    }

    [SupportedOSPlatform("windows")]
    private static AdapterHardwareFacts Read(Guid id, OperationalStatus status)
    {
        if (ConvertInterfaceGuidToLuid(in id, out ulong luid) != 0)
            return default;
        var row = new IfRow2 { InterfaceLuid = luid };
        return GetIfEntry2(ref row) == 0
            ? ToFacts(row.InterfaceAndOperStatusFlags, status, () => IsDevicePresent(id))
            : default;
    }

    /// <summary>A failed presence lookup leaves only that value unknown; the flags are kept.</summary>
    internal static AdapterHardwareFacts ToFacts(byte flags, OperationalStatus status, Func<bool?> isDevicePresent)
    {
        bool hardware = (flags & 1) != 0;
        bool filter = (flags & 2) != 0;
        bool? present = null;
        if (hardware && status == OperationalStatus.NotPresent)
        {
            try { present = isDevicePresent(); }
            catch (Exception) { /* unknown */ }
        }
        return new AdapterHardwareFacts(hardware, filter, present);
    }

    /// <summary>
    /// Looks for the adapter among the network devices currently in the machine. Disabled devices
    /// and devices with a driver problem are included; removed ones are not.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool? IsDevicePresent(Guid adapterId)
        => IsDevicePresent(adapterId, ListPresentDevices(), ReadAdapterId);

    /// <param name="adapterId">The adapter to look for.</param>
    /// <param name="devices">The present network devices, or null when they cannot be listed.</param>
    /// <param name="readAdapterId">The adapter of a device, or null when it cannot be identified.</param>
    /// <returns>True when a device matches; false only when every device was identified and none
    /// matches; null otherwise.</returns>
    internal static bool? IsDevicePresent(
        Guid adapterId, IReadOnlyList<string>? devices, Func<string, Guid?> readAdapterId)
    {
        if (devices is null)
            return null;

        bool complete = true;
        foreach (string device in devices)
        {
            Guid? candidate = readAdapterId(device);
            if (candidate == adapterId)
                return true;
            complete &= candidate is not null;
        }
        return complete ? false : null;
    }

    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<string>? ListPresentDevices()
    {
        const uint PresentDevicesOfClass = 0x100 | 0x200; // CM_GETIDLIST_FILTER_PRESENT | _CLASS
        if (CM_Get_Device_ID_List_SizeW(out uint length, NetworkClass, PresentDevicesOfClass) != 0)
            return null;
        var ids = new char[length];
        if (CM_Get_Device_ID_ListW(NetworkClass, ids, length, PresentDevicesOfClass) != 0)
            return null;
        return new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    [SupportedOSPlatform("windows")]
    internal static Guid? ReadAdapterId(string device)
    {
        const uint QueryValue = 1;   // KEY_QUERY_VALUE
        const uint OpenExisting = 1; // RegDisposition_OpenExisting
        const uint SoftwareKey = 1;  // CM_REGISTRY_SOFTWARE
        if (CM_Locate_DevNodeW(out uint node, device, 0) != 0)
            return null;
        uint result = CM_Open_DevNode_Key(node, QueryValue, 0, OpenExisting, out SafeRegistryHandle handle, SoftwareKey);
        using (handle)
        {
            if (result != 0)
                return null;
            using RegistryKey key = RegistryKey.FromHandle(handle);
            return Guid.TryParse(key.GetValue("NetCfgInstanceId") as string, out Guid id) ? id : null;
        }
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

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Open_DevNode_Key(
        uint node, uint access, uint hardwareProfile, uint disposition, out SafeRegistryHandle key, uint flags);
}
