using System.Net.Sockets;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// Small, bounded socket read/write helpers shared by the proxy negotiators. Every read
/// is capped and treats a premature peer shutdown as a handshake failure, so a truncating
/// or silent proxy cannot hang or over-allocate.
/// </summary>
internal static class ProxyIo
{
    /// <summary>Writes the whole buffer, looping until every byte is accepted or the token fires.</summary>
    public static async Task WriteAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int n = await socket.SendAsync(data.Slice(offset), SocketFlags.None, ct).ConfigureAwait(false);
            if (n <= 0)
                throw new ProxyNegotiationException("proxy closed the connection while the handshake request was being sent");
            offset += n;
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes into <paramref name="destination"/>.
    /// Throws <see cref="ProxyNegotiationException"/> if the peer shuts down first.
    /// </summary>
    public static async Task ReadExactAsync(Socket socket, Memory<byte> destination, int count, CancellationToken ct)
    {
        if (count > destination.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        int read = 0;
        while (read < count)
        {
            int n = await socket.ReceiveAsync(destination.Slice(read, count - read), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0)
                throw new ProxyNegotiationException(
                    $"proxy closed the connection after {read} of {count} expected handshake bytes");
            read += n;
        }
    }
}
