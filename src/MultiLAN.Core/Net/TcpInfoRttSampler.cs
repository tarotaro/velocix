using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>
/// Reads the smoothed RTT of a TCP connection from Windows' TCP_INFO_v0 (VELO-102).
/// Everything that is not a real measurement maps to null.
/// </summary>
public sealed class TcpInfoRttSampler : ITcpRttSampler
{
    private readonly ITcpInfoNativeApi _native;

    public TcpInfoRttSampler() : this(new WindowsTcpInfoNativeApi()) { }

    internal TcpInfoRttSampler(ITcpInfoNativeApi native) => _native = native;

    public TimeSpan? TrySample(Socket socket)
    {
        var info = TcpInfoV0.TryReadConnected(socket, _native);
        if (info is null) return null;

        // 0 and the all-ones sentinel mean "no sample yet", not a 0 µs / 71 min round trip.
        uint rttUs = TcpInfoV0.ReadUInt32(info, TcpInfoV0.RttUsOffset);
        if (rttUs is 0 or uint.MaxValue || TcpInfoV0.ReadUInt32(info, TcpInfoV0.MinRttUsOffset) == uint.MaxValue) return null;

        return new TimeSpan(rttUs * TimeSpan.TicksPerMicrosecond);
    }
}
