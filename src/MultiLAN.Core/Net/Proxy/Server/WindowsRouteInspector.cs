using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// <see cref="IRouteInspector"/> backed by IP Helper <c>GetBestInterfaceEx</c>: read-only
/// query of the interface Windows' routing table would use for a destination. Never changes
/// routing. Returns null off Windows or when the query fails (the policy then goes direct).
/// </summary>
public sealed class WindowsRouteInspector : IRouteInspector
{
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetBestInterfaceEx(byte[] pDestAddr, out uint pdwBestIfIndex);

    public int? GetBestInterfaceIndex(IPAddress destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!OperatingSystem.IsWindows()) return null;

        SocketAddress sa = new IPEndPoint(destination, 0).Serialize();
        // SOCKADDR_IN (16) / SOCKADDR_IN6 (28) in native Windows layout.
        var buffer = new byte[Math.Max(sa.Size, destination.AddressFamily == AddressFamily.InterNetworkV6 ? 28 : 16)];
        for (int i = 0; i < sa.Size; i++) buffer[i] = sa[i];

        int rc = GetBestInterfaceEx(buffer, out uint index);
        return rc == 0 ? (int)index : null;
    }
}
