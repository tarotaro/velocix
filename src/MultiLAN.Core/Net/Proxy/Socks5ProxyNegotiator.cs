using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// SOCKS5 CONNECT negotiator (RFC 1928), no-authentication method only.
///
/// Offers a single method (<c>0x00</c> NO AUTHENTICATION REQUIRED); if the proxy selects
/// anything else — including <c>0xFF</c> "no acceptable methods" or a username/password
/// demand — the handshake fails cleanly without offering or echoing any credential. The
/// CONNECT request addresses the target by its IPv4/IPv6 literal (we already hold a
/// resolved <see cref="IPEndPoint"/>), and the bound-address reply is consumed exactly so
/// no tunnel payload is read past the handshake.
/// </summary>
public sealed class Socks5ProxyNegotiator : ITcpProxyNegotiator
{
    private const byte Version = 0x05;
    private const byte MethodNoAuth = 0x00;
    private const byte MethodNoneAcceptable = 0xFF;
    private const byte CmdConnect = 0x01;
    private const byte Reserved = 0x00;
    private const byte AtypIpv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIpv6 = 0x04;

    public string Scheme => "socks5";

    public async Task NegotiateAsync(Socket socket, IPEndPoint target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(target);

        AddressFamily family = target.Address.AddressFamily;
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ProxyNegotiationException($"SOCKS5 cannot address target family {family}");

        // --- Method negotiation: offer only no-auth. ---
        await ProxyIo.WriteAllAsync(socket, new byte[] { Version, 0x01, MethodNoAuth }, cancellationToken).ConfigureAwait(false);

        var methodReply = new byte[2];
        await ProxyIo.ReadExactAsync(socket, methodReply, 2, cancellationToken).ConfigureAwait(false);
        if (methodReply[0] != Version)
            throw new ProxyNegotiationException("SOCKS5 proxy returned an unexpected protocol version");
        if (methodReply[1] == MethodNoneAcceptable)
            throw new ProxyNegotiationException("SOCKS5 proxy rejected the no-authentication method");
        if (methodReply[1] != MethodNoAuth)
            throw new ProxyNegotiationException($"SOCKS5 proxy selected unsupported auth method 0x{methodReply[1]:X2}");

        // --- CONNECT request. ---
        byte[] addressBytes = target.Address.GetAddressBytes();
        byte atyp = family == AddressFamily.InterNetwork ? AtypIpv4 : AtypIpv6;
        var request = new byte[4 + addressBytes.Length + 2];
        request[0] = Version;
        request[1] = CmdConnect;
        request[2] = Reserved;
        request[3] = atyp;
        Array.Copy(addressBytes, 0, request, 4, addressBytes.Length);
        int port = target.Port;
        request[^2] = (byte)(port >> 8);
        request[^1] = (byte)(port & 0xFF);
        await ProxyIo.WriteAllAsync(socket, request, cancellationToken).ConfigureAwait(false);

        // --- CONNECT reply: VER REP RSV ATYP BND.ADDR BND.PORT ---
        var head = new byte[4];
        await ProxyIo.ReadExactAsync(socket, head, 4, cancellationToken).ConfigureAwait(false);
        if (head[0] != Version)
            throw new ProxyNegotiationException("SOCKS5 proxy returned an unexpected protocol version");
        if (head[1] != 0x00)
            throw new ProxyNegotiationException($"SOCKS5 proxy refused CONNECT: {DescribeReply(head[1])}");

        // Drain the bound-address + port so the socket is positioned at the tunnel stream.
        int boundAddressLength = head[3] switch
        {
            AtypIpv4 => 4,
            AtypIpv6 => 16,
            AtypDomain => await ReadDomainLengthAsync(socket, cancellationToken).ConfigureAwait(false),
            _ => throw new ProxyNegotiationException($"SOCKS5 proxy returned an unknown address type 0x{head[3]:X2}"),
        };

        var tail = new byte[boundAddressLength + 2]; // bound address + 2-byte port
        await ProxyIo.ReadExactAsync(socket, tail, tail.Length, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadDomainLengthAsync(Socket socket, CancellationToken ct)
    {
        var lengthByte = new byte[1];
        await ProxyIo.ReadExactAsync(socket, lengthByte, 1, ct).ConfigureAwait(false);
        return lengthByte[0];
    }

    private static string DescribeReply(byte rep) => rep switch
    {
        0x01 => "general SOCKS server failure",
        0x02 => "connection not allowed by ruleset",
        0x03 => "network unreachable",
        0x04 => "host unreachable",
        0x05 => "connection refused",
        0x06 => "TTL expired",
        0x07 => "command not supported",
        0x08 => "address type not supported",
        _ => $"reply code 0x{rep:X2}",
    };
}
