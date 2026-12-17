using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// HTTP <c>CONNECT</c> tunnel negotiator (RFC 7231 §4.3.6), no authentication.
///
/// Sends a single <c>CONNECT host:port HTTP/1.1</c> request, then reads the status line
/// and headers up to the terminating blank line, bounded by a configured byte cap and
/// read one byte at a time so no tunnel payload is ever consumed past the handshake. A
/// 2xx status establishes the tunnel; anything else (including 407 Proxy Authentication
/// Required) fails with the status code only — the response body and any
/// <c>Proxy-Authenticate</c> challenge are never surfaced.
/// </summary>
public sealed class HttpConnectProxyNegotiator : ITcpProxyNegotiator
{
    private readonly int _maxResponseBytes;

    public HttpConnectProxyNegotiator(int maxResponseBytes = ProxySettings.DefaultMaxHandshakeResponseBytes)
    {
        if (maxResponseBytes < ProxySettings.MinHandshakeResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(maxResponseBytes));
        _maxResponseBytes = maxResponseBytes;
    }

    public string Scheme => "http-connect";

    public async Task NegotiateAsync(Socket socket, IPEndPoint target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(target);

        string authority = FormatAuthority(target);
        string request =
            $"CONNECT {authority} HTTP/1.1\r\n" +
            $"Host: {authority}\r\n" +
            "\r\n";

        await ProxyIo.WriteAllAsync(socket, Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);

        string statusLine = await ReadStatusAndHeadersAsync(socket, cancellationToken).ConfigureAwait(false);
        int status = ParseStatusCode(statusLine);
        if (status is < 200 or > 299)
            throw new ProxyNegotiationException($"HTTP proxy refused CONNECT with status {status}");
    }

    /// <summary>
    /// Formats the CONNECT authority. IPv6 literals are bracketed per RFC 7230 §5.3.
    /// </summary>
    internal static string FormatAuthority(IPEndPoint target) =>
        target.Address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{target.Address}]:{target.Port}"
            : $"{target.Address}:{target.Port}";

    /// <summary>
    /// Reads bytes one at a time until the CRLFCRLF header terminator, bounded by the byte
    /// cap. Returns the first (status) line. Reading singly guarantees we stop exactly at
    /// the end of the headers and never swallow the first tunnel bytes.
    /// </summary>
    private async Task<string> ReadStatusAndHeadersAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[_maxResponseBytes];
        var one = new byte[1];
        int count = 0;

        while (true)
        {
            if (count >= _maxResponseBytes)
                throw new ProxyNegotiationException(
                    $"HTTP proxy handshake exceeded {_maxResponseBytes} bytes without a complete header");

            await ProxyIo.ReadExactAsync(socket, one, 1, ct).ConfigureAwait(false);
            buffer[count++] = one[0];

            if (count >= 4 &&
                buffer[count - 4] == (byte)'\r' && buffer[count - 3] == (byte)'\n' &&
                buffer[count - 2] == (byte)'\r' && buffer[count - 1] == (byte)'\n')
            {
                break;
            }
        }

        string headerBlock = Encoding.ASCII.GetString(buffer, 0, count);
        int firstLineEnd = headerBlock.IndexOf("\r\n", StringComparison.Ordinal);
        return firstLineEnd >= 0 ? headerBlock[..firstLineEnd] : headerBlock;
    }

    /// <summary>Parses "HTTP/1.x NNN ..." and returns NNN; throws on a malformed status line.</summary>
    private static int ParseStatusCode(string statusLine)
    {
        // Expected: HTTP/<ver> <code> <reason>
        string[] parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            !parts[0].StartsWith("HTTP/", StringComparison.Ordinal) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int code) ||
            code is < 100 or > 599)
        {
            throw new ProxyNegotiationException("HTTP proxy returned a malformed status line");
        }
        return code;
    }
}
