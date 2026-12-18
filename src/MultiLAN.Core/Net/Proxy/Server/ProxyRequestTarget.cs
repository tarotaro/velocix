using System.Net;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// The destination a local client asked the forward-proxy server to reach, parsed from an
/// HTTP <c>CONNECT</c> authority or a SOCKS5 <c>CONNECT</c> request. The host is carried as
/// text and resolved by the server through the normal system resolver (VELOCIX never
/// hijacks DNS); when the client addressed the target by IP literal, <see cref="Literal"/>
/// holds the parsed address and no DNS lookup is needed.
/// </summary>
public sealed class ProxyRequestTarget
{
    /// <param name="host">The requested host: a domain name or the textual form of an IP literal.</param>
    /// <param name="port">The requested TCP port (1..65535).</param>
    /// <param name="literal">The parsed IP literal when the client used one; null for a domain name.</param>
    public ProxyRequestTarget(string host, int port, IPAddress? literal)
    {
        Host = host;
        Port = port;
        Literal = literal;
    }

    /// <summary>The requested host — a domain name, or the textual form of an IP literal.</summary>
    public string Host { get; }

    /// <summary>The requested TCP port.</summary>
    public int Port { get; }

    /// <summary>The IP literal the client addressed, or null when the client used a domain name.</summary>
    public IPAddress? Literal { get; }

    /// <summary>True when the client addressed the target by IP literal (no DNS lookup required).</summary>
    public bool IsLiteral => Literal is not null;

    public override string ToString() =>
        Literal is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 }
            ? $"[{Host}]:{Port}"
            : $"{Host}:{Port}";
}
