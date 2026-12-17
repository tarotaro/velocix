namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// Thrown when a proxy handshake cannot be completed: the proxy rejected the tunnel,
/// demanded authentication we do not provide, returned a malformed reply, or closed the
/// connection mid-handshake.
///
/// Messages are deliberately coarse — a status code, a SOCKS5 reply code, or a short
/// shape description. Raw proxy reply bytes (which may carry authentication challenges or
/// other sensitive material) are never embedded, and tunnel payload/TLS plaintext is never
/// seen by the handshake at all.
/// </summary>
public sealed class ProxyNegotiationException : Exception
{
    public ProxyNegotiationException(string message) : base(message) { }

    public ProxyNegotiationException(string message, Exception? inner) : base(message, inner) { }
}
