using System.Buffers.Binary;
using System.Net.Sockets;

namespace MultiLAN.Core.Net;

internal static class TcpInfoV0
{
    // TCP_INFO_v0 layout (mstcpip.h, natural alignment).
    internal const int TcpInfoV0Size = 88;
    internal const int StateOffset = 0;
    internal const int RttUsOffset = 20;
    internal const int MinRttUsOffset = 24;

    internal const int BytesRetransOffset = 68;

    // TCPSTATE (mstcpip.h): the states between ESTABLISHED and LAST_ACK belong to a
    // connection that completed its handshake and still has live TCP state.
    internal const uint StateEstablished = 4;
    internal const uint StateLastAck = 9;

    internal static byte[]? TryReadConnected(Socket socket, ITcpInfoNativeApi native)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (!native.IsSupported) return null;

        var info = new byte[TcpInfoV0Size];
        try
        {
            if (native.Query(socket, info) < TcpInfoV0Size) return null;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException
                                      or InvalidOperationException or NotSupportedException)
        {
            return null; // not connected, closed underneath us, or not supported by the provider
        }

        uint state = ReadUInt32(info, StateOffset);
        if (state is < StateEstablished or > StateLastAck) return null;

        return info;
    }

    internal static uint ReadUInt32(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, sizeof(uint)));
}
