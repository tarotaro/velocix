using System.Runtime.InteropServices;

namespace MultiLAN.Core.Detection;

/// <summary>
/// Reads whether a Windows adapter is backed by physical hardware
/// (MIB_IF_ROW2.HardwareInterface). Diagnostics and display only — never used for NIC selection.
/// </summary>
internal static class WindowsHardwareInterface
{
    // Windows SDK netioapi.h: MIB_IF_ROW2. Reserve the complete output row; only the
    // InterfaceIndex input key and the InterfaceAndOperStatusFlags byte are accessed.
    // HardwareInterface is bit 0 of that byte. Offsets and size are the computed x64
    // layout (x86 offsets below 1188 are identical); the buffer is allocated at the full
    // size so the native call can never overrun it.
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct IfRow2
    {
        [FieldOffset(8)] public uint InterfaceIndex;
        [FieldOffset(1152)] public byte InterfaceAndOperStatusFlags;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref IfRow2 row);

    /// <returns>True when the OS reports physical-hardware backing, false when it does not,
    /// or null when the flag cannot be read (non-Windows, invalid index, or a failed call).</returns>
    internal static bool? Read(int interfaceIndex)
    {
        if (!OperatingSystem.IsWindows() || interfaceIndex <= 0)
            return null;

        var row = new IfRow2 { InterfaceIndex = (uint)interfaceIndex };
        return GetIfEntry2(ref row) == 0 ? (row.InterfaceAndOperStatusFlags & 1) != 0 : null;
    }
}