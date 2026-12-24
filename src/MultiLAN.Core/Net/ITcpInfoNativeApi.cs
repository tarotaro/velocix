using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>
/// The native query behind <see cref="TcpInfoRttSampler"/>, as a seam so tests can supply
/// raw TCP_INFO_v0 buffers and failures on any OS.
/// </summary>
internal interface ITcpInfoNativeApi
{
    /// <summary>True when this OS version provides SIO_TCP_INFO.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Fills <paramref name="tcpInfoV0"/> and returns the number of bytes written; throws
    /// (typically <see cref="SocketException"/>) when the query fails.
    /// </summary>
    int Query(Socket socket, byte[] tcpInfoV0);
}

/// <summary>
/// SIO_TCP_INFO through <see cref="Socket.IOControl(int, byte[], byte[])"/>. Read-only and
/// needs no elevation. Returns TCP counters only, never socket content.
/// </summary>
internal sealed class WindowsTcpInfoNativeApi : ITcpInfoNativeApi
{
    /// <summary>mstcpip.h: SIO_TCP_INFO = _WSAIORW(IOC_VENDOR, 39).</summary>
    internal const int SioTcpInfo = unchecked((int)0xD8000027);

    /// <summary>TCP_INFO_v0 requires Windows 10 version 1703.</summary>
    public bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063);

    // The input buffer is a DWORD with the requested structure version: 0 = TCP_INFO_v0.
    public int Query(Socket socket, byte[] tcpInfoV0) =>
        socket.IOControl(SioTcpInfo, new byte[sizeof(uint)], tcpInfoV0);
}
