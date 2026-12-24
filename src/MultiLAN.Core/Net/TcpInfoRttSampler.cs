using System.Buffers.Binary;
using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>
/// Reads the smoothed RTT of a TCP connection from Windows' TCP_INFO_v0 (VELO-102).
/// Everything that is not a real measurement maps to null.
/// </summary>
public sealed class TcpInfoRttSampler : ITcpRttSampler
{
    // TCP_INFO_v0 layout (mstcpip.h, natural alignment).
    internal const int TcpInfoV0Size = 88;
    internal const int StateOffset = 0;
    internal const int RttUsOffset = 20;
    internal const int MinRttUsOffset = 24;

    // TCPSTATE (mstcpip.h): the states between ESTABLISHED and LAST_ACK belong to a
    // connection that completed its handshake and still has live TCP state.
    internal const uint StateEstablished = 4;
    internal const uint StateLastAck = 9;

    private readonly ITcpInfoNativeApi _native;

    public TcpInfoRttSampler() : this(new WindowsTcpInfoNativeApi()) { }

    internal TcpInfoRttSampler(ITcpInfoNativeApi native) => _native = native;

    public TimeSpan? TrySample(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (!_native.IsSupported) return null;

        var info = new byte[TcpInfoV0Size];
        try
        {
            if (_native.Query(socket, info) < TcpInfoV0Size) return null;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException
                                      or InvalidOperationException or NotSupportedException)
        {
            return null; // not connected, closed underneath us, or not supported by the provider
        }

        uint state = ReadUInt32(info, StateOffset);
        if (state is < StateEstablished or > StateLastAck) return null;

        // 0 and the all-ones sentinel mean "no sample yet", not a 0 µs / 71 min round trip.
        uint rttUs = ReadUInt32(info, RttUsOffset);
        if (rttUs is 0 or uint.MaxValue || ReadUInt32(info, MinRttUsOffset) == uint.MaxValue) return null;

        return new TimeSpan(rttUs * TimeSpan.TicksPerMicrosecond);
    }

    private static uint ReadUInt32(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, sizeof(uint)));
}
