using System.Runtime.InteropServices;

namespace MultiLAN.Core.Detection;

/// <summary>Reads a Windows interface's current NET_LUID. Resolve again after topology changes.</summary>
public static class InterfaceLuidResolver
{
    /// <returns>The runtime LUID, or null when the index cannot be resolved.</returns>
    public static ulong? Resolve(int interfaceIndex) =>
        Resolve(interfaceIndex, OperatingSystem.IsWindows(), ConvertInterfaceIndexToLuid);

    internal delegate uint ConvertIndex(uint index, out ulong luid);

    internal static ulong? Resolve(int interfaceIndex, bool isWindows, ConvertIndex convert)
    {
        if (!isWindows || interfaceIndex <= 0)
            return null;

        return convert((uint)interfaceIndex, out ulong luid) == 0 ? luid : null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid);
}
