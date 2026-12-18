using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>Inbound protocol spoken by a local proxy client.</summary>
public enum ProxyClientProtocol
{
    Socks5,
    HttpConnect,

    /// <summary>Plain-HTTP absolute-form request (<c>GET http://host/path</c>), forwarded with Connection: close.</summary>
    HttpForward,
}

/// <summary>Why a request could not be served; mapped to a protocol-specific error reply.</summary>
public enum ProxyFailure
{
    BadRequest,
    CommandNotSupported,
    NotAllowed,
    HostUnreachable,
    ConnectionRefused,
    GeneralFailure,
}

/// <summary>Thrown by <see cref="ProxyRequestReader"/> on a malformed / unsupported request.</summary>
public sealed class ProxyRequestException : Exception
{
    public ProxyRequestException(ProxyFailure failure, string message) : base(message) => Failure = failure;
    public ProxyFailure Failure { get; }

    /// <summary>Protocol detected before the failure (null = unknown, e.g. SOCKS4: close without reply).</summary>
    public ProxyClientProtocol? Protocol { get; internal set; }
}

/// <summary>
/// A parsed inbound proxy request: the destination (host name or IP literal + port) and the
/// bytes that must be written to the upstream right after it connects (for HTTP forwarding
/// the rewritten request head; for CONNECT any bytes the client already sent past the header).
/// </summary>
public sealed record ProxyRequest(ProxyClientProtocol Protocol, string Host, int Port, byte[] InitialUpstreamData);

/// <summary>
/// Server side of the local proxy handshake (VELO-29): SOCKS5 (RFC 1928, no-auth, CONNECT
/// only) and HTTP/1.1 CONNECT (RFC 9110 §9.3.6) / absolute-form plain HTTP, auto-detected from
/// the first byte so one loopback port serves both. TLS inside a CONNECT / SOCKS tunnel is
/// never parsed or decrypted: after the handshake the bytes are relayed opaquely.
/// </summary>
public static class ProxyRequestReader
{
    /// <summary>Upper bound on an HTTP request head (request line + headers).</summary>
    public const int MaxHttpHeadBytes = 16 * 1024;

    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    /// <summary>Reads and parses one request from <paramref name="stream"/>. SOCKS5 replies for the method negotiation are written here.</summary>
    public static async Task<ProxyRequest> ReadAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var first = new byte[1];
        if (await stream.ReadAsync(first, ct).ConfigureAwait(false) == 0)
            throw new ProxyRequestException(ProxyFailure.BadRequest, "client closed before sending a request");

        if (first[0] == 0x04)
            throw new ProxyRequestException(ProxyFailure.CommandNotSupported, "SOCKS4 is not supported");

        ProxyClientProtocol detected = first[0] == 0x05 ? ProxyClientProtocol.Socks5 : ProxyClientProtocol.HttpConnect;
        try
        {
            return detected == ProxyClientProtocol.Socks5
                ? await ReadSocks5Async(stream, ct).ConfigureAwait(false)
                : await ReadHttpAsync(stream, first[0], ct).ConfigureAwait(false);
        }
        catch (ProxyRequestException ex) when (ex.Protocol is null)
        {
            ex.Protocol = detected;
            throw;
        }
    }

    private static async Task<ProxyRequest> ReadSocks5Async(Stream stream, CancellationToken ct)
    {
        // Greeting: VER(already read) NMETHODS METHODS...
        byte nMethods = await ReadByteAsync(stream, ct).ConfigureAwait(false);
        if (nMethods == 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "SOCKS5 greeting offers no methods");
        var methods = new byte[nMethods];
        await stream.ReadExactlyAsync(methods, ct).ConfigureAwait(false);
        if (Array.IndexOf(methods, (byte)0x00) < 0)
        {
            await stream.WriteAsync(new byte[] { 0x05, 0xFF }, ct).ConfigureAwait(false);
            throw new ProxyRequestException(ProxyFailure.NotAllowed, "SOCKS5 client requires authentication (unsupported)");
        }
        await stream.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);

        // Request: VER CMD RSV ATYP DST.ADDR DST.PORT
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        if (head[0] != 0x05) throw new ProxyRequestException(ProxyFailure.BadRequest, "bad SOCKS5 request version");

        string host;
        switch (head[3])
        {
            case 0x01:
            {
                var a = new byte[4];
                await stream.ReadExactlyAsync(a, ct).ConfigureAwait(false);
                host = new IPAddress(a).ToString();
                break;
            }
            case 0x04:
            {
                var a = new byte[16];
                await stream.ReadExactlyAsync(a, ct).ConfigureAwait(false);
                host = new IPAddress(a).ToString();
                break;
            }
            case 0x03:
            {
                byte len = await ReadByteAsync(stream, ct).ConfigureAwait(false);
                if (len == 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "empty SOCKS5 domain name");
                var d = new byte[len];
                await stream.ReadExactlyAsync(d, ct).ConfigureAwait(false);
                host = Encoding.ASCII.GetString(d);
                if (!IsValidHostName(host)) throw new ProxyRequestException(ProxyFailure.BadRequest, "invalid SOCKS5 domain name");
                break;
            }
            default:
                throw new ProxyRequestException(ProxyFailure.BadRequest, "unsupported SOCKS5 address type");
        }

        var p = new byte[2];
        await stream.ReadExactlyAsync(p, ct).ConfigureAwait(false);
        int port = BinaryPrimitives.ReadUInt16BigEndian(p);

        // UDP ASSOCIATE / BIND are out of scope (UDP/QUIC is a separate phase): the client
        // falls back to its normal behaviour; nothing is blocked at the OS level.
        if (head[1] != 0x01)
            throw new ProxyRequestException(ProxyFailure.CommandNotSupported, $"SOCKS5 command 0x{head[1]:x2} is not supported");
        if (port == 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "SOCKS5 destination port 0");

        return new ProxyRequest(ProxyClientProtocol.Socks5, host, port, Array.Empty<byte>());
    }

    private static async Task<ProxyRequest> ReadHttpAsync(Stream stream, byte firstByte, CancellationToken ct)
    {
        var buffer = new byte[MaxHttpHeadBytes];
        buffer[0] = firstByte;
        int filled = 1;
        int headEnd;
        while ((headEnd = IndexOf(buffer.AsSpan(0, filled), HeaderTerminator)) < 0)
        {
            if (filled == buffer.Length)
                throw new ProxyRequestException(ProxyFailure.BadRequest, "HTTP request head too large");
            int n = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "client closed inside the HTTP request head");
            filled += n;
        }

        int bodyStart = headEnd + HeaderTerminator.Length;
        string head = Encoding.Latin1.GetString(buffer, 0, headEnd);
        byte[] leftover = buffer.AsSpan(bodyStart, filled - bodyStart).ToArray();

        string[] lines = head.Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || !requestLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new ProxyRequestException(ProxyFailure.BadRequest, "malformed HTTP request line");

        string method = requestLine[0];
        string target = requestLine[1];
        string version = requestLine[2];

        if (string.Equals(method, "CONNECT", StringComparison.Ordinal))
        {
            (string host, int port) = ParseAuthority(target, defaultPort: null);
            return new ProxyRequest(ProxyClientProtocol.HttpConnect, host, port, leftover);
        }

        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw new ProxyRequestException(ProxyFailure.BadRequest,
                "only CONNECT and absolute-form http:// requests are supported by the proxy");

        string rest = target["http://".Length..];
        int slash = rest.IndexOfAny(new[] { '/', '?' });
        string authority = slash < 0 ? rest : rest[..slash];
        string path = slash < 0 ? "/" : rest[slash..];
        if (path.StartsWith('?')) path = "/" + path;
        if (authority.Contains('@'))
            throw new ProxyRequestException(ProxyFailure.BadRequest, "userinfo in proxy request URI is not supported");
        (string fhost, int fport) = ParseAuthority(authority, defaultPort: 80);

        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(path).Append(' ').Append(version).Append("\r\n");
        bool hasHost = false;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "malformed HTTP header line");
            string name = line[..colon].Trim();
            if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;
            sb.Append(line).Append("\r\n");
        }
        if (!hasHost) sb.Append("Host: ").Append(authority).Append("\r\n");
        // One request per upstream connection: the next request may target another host.
        sb.Append("Connection: close\r\n\r\n");

        byte[] rewritten = Encoding.Latin1.GetBytes(sb.ToString());
        byte[] initial = new byte[rewritten.Length + leftover.Length];
        rewritten.CopyTo(initial, 0);
        leftover.CopyTo(initial, rewritten.Length);
        return new ProxyRequest(ProxyClientProtocol.HttpForward, fhost, fport, initial);
    }

    /// <summary>Parses <c>host:port</c>, <c>[v6]:port</c> (and, with a default port, a bare host).</summary>
    internal static (string Host, int Port) ParseAuthority(string authority, int? defaultPort)
    {
        string host;
        string? portText = null;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0) throw new ProxyRequestException(ProxyFailure.BadRequest, "malformed IPv6 authority");
            host = authority[1..close];
            string after = authority[(close + 1)..];
            if (after.Length > 0)
            {
                if (after[0] != ':') throw new ProxyRequestException(ProxyFailure.BadRequest, "malformed authority");
                portText = after[1..];
            }
            if (!IPAddress.TryParse(host, out IPAddress? v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ProxyRequestException(ProxyFailure.BadRequest, "invalid IPv6 literal");
        }
        else
        {
            int colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                host = authority[..colon];
                portText = authority[(colon + 1)..];
            }
            else
            {
                host = authority;
            }
            if (!IsValidHostName(host)) throw new ProxyRequestException(ProxyFailure.BadRequest, "invalid host");
        }

        int port;
        if (portText is null)
        {
            if (defaultPort is null) throw new ProxyRequestException(ProxyFailure.BadRequest, "CONNECT target requires a port");
            port = defaultPort.Value;
        }
        else if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
        {
            throw new ProxyRequestException(ProxyFailure.BadRequest, "invalid port");
        }

        return (host, port);
    }

    internal static bool IsValidHostName(string host)
    {
        if (host.Length is 0 or > 253) return false;
        if (IPAddress.TryParse(host, out _)) return true;
        foreach (char c in host)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')) return false;
        }
        return !host.StartsWith('.') && !host.Contains("..", StringComparison.Ordinal);
    }

    private static async Task<byte> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var b = new byte[1];
        await stream.ReadExactlyAsync(b, ct).ConfigureAwait(false);
        return b[0];
    }

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) => haystack.IndexOf(needle);

    /// <summary>Success reply for the protocol (nothing for plain HTTP forwarding: the origin answers).</summary>
    public static byte[] SuccessReply(ProxyClientProtocol protocol) => protocol switch
    {
        ProxyClientProtocol.Socks5 => new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
        ProxyClientProtocol.HttpConnect => "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(),
        _ => Array.Empty<byte>(),
    };

    /// <summary>Protocol-specific error reply. Never echoes request content.</summary>
    public static byte[] ErrorReply(ProxyClientProtocol protocol, ProxyFailure failure)
    {
        if (protocol == ProxyClientProtocol.Socks5)
        {
            byte rep = failure switch
            {
                ProxyFailure.NotAllowed => 0x02,
                ProxyFailure.HostUnreachable => 0x04,
                ProxyFailure.ConnectionRefused => 0x05,
                ProxyFailure.CommandNotSupported => 0x07,
                ProxyFailure.BadRequest => 0x01,
                _ => 0x01,
            };
            return new byte[] { 0x05, rep, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
        }

        string status = failure switch
        {
            ProxyFailure.BadRequest => "400 Bad Request",
            ProxyFailure.CommandNotSupported => "501 Not Implemented",
            ProxyFailure.NotAllowed => "403 Forbidden",
            ProxyFailure.HostUnreachable => "502 Bad Gateway",
            ProxyFailure.ConnectionRefused => "502 Bad Gateway",
            _ => "502 Bad Gateway",
        };
        return Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
    }
}
