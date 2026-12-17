namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// The outbound relay strategy the connection engine uses when opening a connection.
/// <see cref="Direct"/> is the default and preserves the Phase 1/early Phase 2 behaviour
/// (NIC-pinned TCP straight to the target); the proxy kinds tunnel the same NIC-pinned
/// socket through an explicitly configured forward proxy.
/// </summary>
public enum ProxyKind
{
    /// <summary>No proxy: connect the NIC-pinned socket straight to the target (default).</summary>
    Direct = 0,

    /// <summary>Tunnel through an HTTP proxy using the <c>CONNECT</c> method (RFC 7231 §4.3.6).</summary>
    HttpConnect = 1,

    /// <summary>Tunnel through a SOCKS5 proxy with the no-authentication method (RFC 1928).</summary>
    Socks5 = 2,
}
