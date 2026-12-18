using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Server side of the local forward proxy: parses an inbound HTTP <c>CONNECT</c> or SOCKS5
/// <c>CONNECT</c> handshake from a client socket, exposes the requested
/// <see cref="ProxyRequestTarget"/>, and writes the protocol-correct success or failure
/// reply once the server has decided the outcome.
///
/// This is the inverse of the client-side negotiators in the parent namespace
/// (<c>HttpConnectProxyNegotiator</c> / <c>Socks5ProxyNegotiator</c>). Scope (VELO-29): no
/// authentication is offered or accepted, TLS is never decrypted (CONNECT tunnels and the
/// SOCKS5 byte stream are relayed opaquely), and no payload is logged or surfaced. Only the
/// <c>CONNECT</c> command is supported; SOCKS BIND/UDP-ASSOCIATE and non-CONNECT HTTP
/// methods (absolute-form forwarding) are rejected and left to a later phase.
/// </summary>
public sealed class InboundProxyConnection
{
    // SOCKS5 constants (RFC 1928).
    private const byte SocksVersion = 0x05;
    private const byte MethodNoAuth = 0x00;
    private const byte MethodNoneAcceptable = 0xFF;
    private const byte CmdConnect = 0x01;
    private const byte AtypIpv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIpv6 = 0x04;
    private const byte SocksReplySucceeded = 0x00;
    private const byte SocksReplyGeneralFailure = 0x01;
    private const byte SocksReplyNotAllowed = 0x02;
    private const byte SocksReplyHostUnreachable = 0x04;
    private const byte SocksReplyCommandNotSupported = 0x07;

    private readonly Socket _socket;

    private InboundProxyConnection(Socket socket, ProxyProtocol protocol, ProxyRequestTarget target)
    {
        _socket = socket;
        Protocol = protocol;
        Target = target;
    }

    /// <summary>The protocol the client spoke.</summary>
    public ProxyProtocol Protocol { get; }

    /// <summary>The destination the client asked to reach.</summary>
    public ProxyRequestTarget Target { get; }

    /// <summary>
    /// Reads and parses the inbound handshake, performing any in-band protocol step that must
    /// precede reading the target (the SOCKS5 method-selection reply). Returns once the
    /// <c>CONNECT</c> target is known; the caller then applies policy / opens the upstream and
    /// calls <see cref="WriteSucceededAsync"/> or <see cref="WriteFailedAsync"/>.
    /// Throws <see cref="ProxyNegotiationException"/> on a malformed or unsupported handshake.
    /// </summary>
    public static async Task<InboundProxyConnection> AcceptAsync(Socket socket, int maxRequestBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (maxRequestBytes < ProxySettings.MinHandshakeResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(maxRequestBytes));

        byte first = await ReadOneAsync(socket, ct).ConfigureAwait(false);
        return first switch
        {
            SocksVersion => await AcceptSocks5Async(socket, ct).ConfigureAwait(false),
            (byte)'C' => await AcceptHttpConnectAsync(socket, first, maxRequestBytes, ct).ConfigureAwait(false),
            _ => throw new ProxyNegotiationException(
                $"unsupported proxy handshake (first byte 0x{first:X2}); only HTTP CONNECT and SOCKS5 are accepted"),
        };
    }

    /// <summary>Writes the protocol success reply, promoting the socket to an opaque tunnel.</summary>
    public Task WriteSucceededAsync(CancellationToken ct) => Protocol switch
    {
        ProxyProtocol.HttpConnect => ProxyIo.WriteAllAsync(
            _socket, Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), ct),
        ProxyProtocol.Socks5 => ProxyIo.WriteAllAsync(_socket, BuildSocksReply(SocksReplySucceeded), ct),
        _ => throw new InvalidOperationException("unknown protocol"),
    };

    /// <summary>Writes the protocol failure reply for the given reason (no payload is leaked).</summary>
    public Task WriteFailedAsync(ProxyFailure reason, CancellationToken ct) => Protocol switch
    {
        ProxyProtocol.HttpConnect => ProxyIo.WriteAllAsync(
            _socket, Encoding.ASCII.GetBytes(HttpFailureStatus(reason)), ct),
        ProxyProtocol.Socks5 => ProxyIo.WriteAllAsync(_socket, BuildSocksReply(SocksFailureReply(reason)), ct),
        _ => throw new InvalidOperationException("unknown protocol"),
    };

    // ---- SOCKS5 ----

    private static async Task<InboundProxyConnection> AcceptSocks5Async(Socket socket, CancellationToken ct)
    {
        // Greeting: VER(=5, already read) NMETHODS METHODS[NMETHODS].
        byte nMethods = await ReadOneAsync(socket, ct).ConfigureAwait(false);
        if (nMethods == 0)
            throw new ProxyNegotiationException("SOCKS5 greeting offered no methods");

        var methods = new byte[nMethods];
        await ProxyIo.ReadExactAsync(socket, methods, nMethods, ct).ConfigureAwait(false);

        if (Array.IndexOf(methods, MethodNoAuth) < 0)
        {
            // We only support no-auth; tell the client no method is acceptable and give up.
            await ProxyIo.WriteAllAsync(socket, new byte[] { SocksVersion, MethodNoneAcceptable }, ct).ConfigureAwait(false);
            throw new ProxyNegotiationException("SOCKS5 client did not offer the no-authentication method");
        }

        await ProxyIo.WriteAllAsync(socket, new byte[] { SocksVersion, MethodNoAuth }, ct).ConfigureAwait(false);

        // Request: VER CMD RSV ATYP DST.ADDR DST.PORT.
        var head = new byte[4];
        await ProxyIo.ReadExactAsync(socket, head, 4, ct).ConfigureAwait(false);
        if (head[0] != SocksVersion)
            throw new ProxyNegotiationException("SOCKS5 request used an unexpected protocol version");
        if (head[1] != CmdConnect)
        {
            await ProxyIo.WriteAllAsync(socket, BuildSocksReply(SocksReplyCommandNotSupported), ct).ConfigureAwait(false);
            throw new ProxyNegotiationException($"SOCKS5 command 0x{head[1]:X2} is not supported (only CONNECT)");
        }

        (string host, IPAddress? literal) = head[3] switch
        {
            AtypIpv4 => await ReadSocksIpAsync(socket, 4, ct).ConfigureAwait(false),
            AtypIpv6 => await ReadSocksIpAsync(socket, 16, ct).ConfigureAwait(false),
            AtypDomain => await ReadSocksDomainAsync(socket, ct).ConfigureAwait(false),
            _ => throw new ProxyNegotiationException($"SOCKS5 request used an unknown address type 0x{head[3]:X2}"),
        };

        var portBytes = new byte[2];
        await ProxyIo.ReadExactAsync(socket, portBytes, 2, ct).ConfigureAwait(false);
        int port = (portBytes[0] << 8) | portBytes[1];
        if (port is < 1 or > 65535)
            throw new ProxyNegotiationException("SOCKS5 request used an invalid port");

        return new InboundProxyConnection(socket, ProxyProtocol.Socks5, new ProxyRequestTarget(host, port, literal));
    }

    private static async Task<(string Host, IPAddress? Literal)> ReadSocksIpAsync(Socket socket, int length, CancellationToken ct)
    {
        var bytes = new byte[length];
        await ProxyIo.ReadExactAsync(socket, bytes, length, ct).ConfigureAwait(false);
        var ip = new IPAddress(bytes);
        return (ip.ToString(), ip);
    }

    private static async Task<(string Host, IPAddress? Literal)> ReadSocksDomainAsync(Socket socket, CancellationToken ct)
    {
        byte len = await ReadOneAsync(socket, ct).ConfigureAwait(false);
        if (len == 0)
            throw new ProxyNegotiationException("SOCKS5 request used an empty domain name");

        var bytes = new byte[len];
        await ProxyIo.ReadExactAsync(socket, bytes, len, ct).ConfigureAwait(false);
        string host = Encoding.ASCII.GetString(bytes);
        // A domain literal that is actually an IP literal is returned as a literal so the
        // server can skip DNS and so the destination policy sees the real address.
        return IPAddress.TryParse(host, out IPAddress? parsed) ? (host, parsed) : (host, null);
    }

    private static byte[] BuildSocksReply(byte replyCode)
    {
        // VER REP RSV ATYP(IPv4) BND.ADDR(0.0.0.0) BND.PORT(0): clients ignore the bound
        // address for CONNECT, so a zero IPv4 reply is the conventional, minimal form.
        return new byte[] { SocksVersion, replyCode, 0x00, AtypIpv4, 0, 0, 0, 0, 0, 0 };
    }

    private static byte SocksFailureReply(ProxyFailure reason) => reason switch
    {
        ProxyFailure.PolicyRefused => SocksReplyNotAllowed,
        ProxyFailure.UpstreamUnreachable => SocksReplyHostUnreachable,
        _ => SocksReplyGeneralFailure,
    };

    // ---- HTTP CONNECT ----

    private static async Task<InboundProxyConnection> AcceptHttpConnectAsync(Socket socket, byte firstByte, int maxRequestBytes, CancellationToken ct)
    {
        // Read the request line + headers up to the terminating CRLFCRLF, one byte at a time
        // and bounded, so a tunnel byte is never consumed past the handshake (the client waits
        // for our 200 before sending any tunnel data).
        var buffer = new byte[maxRequestBytes];
        buffer[0] = firstByte;
        int count = 1;
        var one = new byte[1];
        while (true)
        {
            if (count >= maxRequestBytes)
                throw new ProxyNegotiationException(
                    $"HTTP CONNECT request exceeded {maxRequestBytes} bytes without a complete header");

            await ProxyIo.ReadExactAsync(socket, one, 1, ct).ConfigureAwait(false);
            buffer[count++] = one[0];
            if (count >= 4 &&
                buffer[count - 4] == (byte)'\r' && buffer[count - 3] == (byte)'\n' &&
                buffer[count - 2] == (byte)'\r' && buffer[count - 1] == (byte)'\n')
            {
                break;
            }
        }

        string block = Encoding.ASCII.GetString(buffer, 0, count);
        int lineEnd = block.IndexOf("\r\n", StringComparison.Ordinal);
        string requestLine = lineEnd >= 0 ? block[..lineEnd] : block;

        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("CONNECT", StringComparison.Ordinal))
            throw new ProxyNegotiationException(
                "only the HTTP CONNECT method is supported (non-CONNECT/absolute-form forwarding is a later phase)");

        (string host, int port, IPAddress? literal) = ParseAuthority(parts[1]);
        return new InboundProxyConnection(socket, ProxyProtocol.HttpConnect, new ProxyRequestTarget(host, port, literal));
    }

    /// <summary>Parses an HTTP authority (host:port), bracketed for IPv6 literals per RFC 7230 §5.3.</summary>
    internal static (string Host, int Port, IPAddress? Literal) ParseAuthority(string authority)
    {
        string host;
        string portText;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0 || close + 1 >= authority.Length || authority[close + 1] != ':')
                throw new ProxyNegotiationException("malformed HTTP CONNECT authority (bad IPv6 literal)");
            host = authority[1..close];
            portText = authority[(close + 2)..];
        }
        else
        {
            int colon = authority.LastIndexOf(':');
            if (colon <= 0 || colon == authority.Length - 1)
                throw new ProxyNegotiationException("HTTP CONNECT authority must be host:port");
            host = authority[..colon];
            portText = authority[(colon + 1)..];
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new ProxyNegotiationException("HTTP CONNECT authority has an invalid port");

        IPAddress? literal = IPAddress.TryParse(host, out IPAddress? parsed) ? parsed : null;
        return (host, port, literal);
    }

    private static string HttpFailureStatus(ProxyFailure reason) => reason switch
    {
        ProxyFailure.PolicyRefused => "HTTP/1.1 403 Forbidden\r\n\r\n",
        ProxyFailure.UpstreamUnreachable => "HTTP/1.1 502 Bad Gateway\r\n\r\n",
        _ => "HTTP/1.1 500 Internal Server Error\r\n\r\n",
    };

    private static async Task<byte> ReadOneAsync(Socket socket, CancellationToken ct)
    {
        var one = new byte[1];
        await ProxyIo.ReadExactAsync(socket, one, 1, ct).ConfigureAwait(false);
        return one[0];
    }
}

/// <summary>Why the forward proxy refused to complete a tunnel (maps to a protocol reply).</summary>
public enum ProxyFailure
{
    /// <summary>The destination was excluded by <see cref="ProxyDestinationPolicy"/>.</summary>
    PolicyRefused,

    /// <summary>The upstream connection could not be established (all NIC attempts failed, or DNS failed).</summary>
    UpstreamUnreachable,
}
