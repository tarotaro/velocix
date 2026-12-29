using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>Reads the local TCP sender's cumulative retransmitted byte count.</summary>
public sealed class TcpInfoRetransmissionSampler
{
    private readonly ITcpInfoNativeApi _native;

    public TcpInfoRetransmissionSampler() : this(new WindowsTcpInfoNativeApi()) { }

    internal TcpInfoRetransmissionSampler(ITcpInfoNativeApi native) => _native = native;

    /// <summary>Returns the raw 32-bit byte counter (which can wrap), or null if unavailable.</summary>
    public uint? TrySample(Socket socket)
    {
        var info = TcpInfoV0.TryReadConnected(socket, _native);
        return info is null ? null : TcpInfoV0.ReadUInt32(info, TcpInfoV0.BytesRetransOffset);
    }
}
