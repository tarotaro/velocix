namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// The inbound proxy protocol a local client spoke to the forward-proxy server
/// (<see cref="ForwardProxyServer"/>). Detected from the first request byte: a SOCKS5
/// greeting starts with <c>0x05</c>; an HTTP <c>CONNECT</c> request starts with the ASCII
/// letter <c>'C'</c>.
/// </summary>
public enum ProxyProtocol
{
    /// <summary>HTTP <c>CONNECT</c> tunnel request (RFC 7231 §4.3.6), no authentication.</summary>
    HttpConnect = 1,

    /// <summary>SOCKS5 <c>CONNECT</c> request (RFC 1928), no-authentication method only.</summary>
    Socks5 = 2,
}
