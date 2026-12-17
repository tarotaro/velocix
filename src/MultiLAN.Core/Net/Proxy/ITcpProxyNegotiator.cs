using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// Performs a single proxy handshake over an already-connected socket, turning a
/// socket connected to the <em>proxy</em> into a tunnel to <paramref name="target"/>.
///
/// The socket's egress NIC has already been pinned by the connector that dialled the
/// proxy; the negotiator only exchanges the protocol handshake and leaves the socket
/// ready for raw application bytes. On any failure the negotiator throws (typically
/// <see cref="ProxyNegotiationException"/>) and does <b>not</b> dispose the socket — the
/// caller that owns the socket is responsible for disposal.
/// </summary>
public interface ITcpProxyNegotiator
{
    /// <summary>A short, log-safe label (e.g. "http-connect", "socks5").</summary>
    string Scheme { get; }

    /// <summary>
    /// Runs the handshake to <paramref name="target"/>. <paramref name="cancellationToken"/>
    /// bounds every read/write (the caller composes connect + handshake under one deadline).
    /// </summary>
    Task NegotiateAsync(Socket socket, IPEndPoint target, CancellationToken cancellationToken);
}
