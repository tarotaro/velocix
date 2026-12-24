using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>
/// Seam for reading the round-trip time the OS measured on a TCP connection (VELO-102).
/// This is the TCP stack's own estimate for an established connection, <b>not</b> the
/// connect latency the engine times itself. Production uses <see cref="TcpInfoRttSampler"/>.
/// </summary>
public interface ITcpRttSampler
{
    /// <summary>
    /// The connection's current RTT, or null when it is unknown (unsupported OS, not
    /// connected, query failed, nothing measured yet). Never an estimate or a placeholder.
    /// </summary>
    TimeSpan? TrySample(Socket socket);
}
