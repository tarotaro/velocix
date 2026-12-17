using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiLAN.Core.Tests;

/// <summary>
/// In-process TCP server that runs a scripted handler per accepted connection. Used to
/// stand in for an HTTP CONNECT / SOCKS5 proxy in loopback tests without any real proxy.
/// </summary>
internal sealed class ScriptedProxyServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public ScriptedProxyServer(Func<Socket, CancellationToken, Task> handler)
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(handler, _cts.Token));
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    private async Task AcceptLoopAsync(Func<Socket, CancellationToken, Task> handler, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    try { await handler(socket, ct).ConfigureAwait(false); }
                    catch { /* scripted handlers may close early */ }
                }, ct);
            }
        }
        catch { /* listener stopped */ }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Scripted proxy-side handshake primitives shared by the proxy tests.</summary>
internal static class FakeProxy
{
    public static async Task SendAsciiAsync(Socket s, string text, CancellationToken ct) =>
        await SendBytesAsync(s, Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);

    public static async Task SendBytesAsync(Socket s, byte[] data, CancellationToken ct)
    {
        int sent = 0;
        while (sent < data.Length)
            sent += await s.SendAsync(data.AsMemory(sent), SocketFlags.None, ct).ConfigureAwait(false);
    }

    /// <summary>Reads a client's HTTP request up to and including the terminating blank line.</summary>
    public static async Task<string> ReadHttpHeadersAsync(Socket s, CancellationToken ct)
    {
        var buf = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReceiveAsync(one, SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) break;
            buf.Add(one[0]);
            int c = buf.Count;
            if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n')
                break;
        }
        return Encoding.ASCII.GetString(buf.ToArray());
    }

    /// <summary>Reads a SOCKS5 greeting (VER, NMETHODS, METHODS[NMETHODS]).</summary>
    public static async Task<byte[]> ReadSocks5GreetingAsync(Socket s, CancellationToken ct)
    {
        var head = new byte[2];
        await ReadExactAsync(s, head, 2, ct).ConfigureAwait(false);
        int nmethods = head[1];
        var methods = new byte[nmethods];
        await ReadExactAsync(s, methods, nmethods, ct).ConfigureAwait(false);
        return head.Concat(methods).ToArray();
    }

    /// <summary>Reads a SOCKS5 CONNECT request (VER CMD RSV ATYP ADDR PORT).</summary>
    public static async Task<byte[]> ReadSocks5RequestAsync(Socket s, CancellationToken ct)
    {
        var head = new byte[4];
        await ReadExactAsync(s, head, 4, ct).ConfigureAwait(false);
        int addrLen = head[3] switch
        {
            0x01 => 4,
            0x04 => 16,
            0x03 => await ReadDomainLenAsync(s, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"unexpected ATYP 0x{head[3]:X2}"),
        };
        var rest = new byte[addrLen + 2];
        await ReadExactAsync(s, rest, rest.Length, ct).ConfigureAwait(false);
        return head.Concat(rest).ToArray();
    }

    private static async Task<int> ReadDomainLenAsync(Socket s, CancellationToken ct)
    {
        var b = new byte[1];
        await ReadExactAsync(s, b, 1, ct).ConfigureAwait(false);
        return b[0];
    }

    public static async Task ReadExactAsync(Socket s, byte[] dst, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReceiveAsync(dst.AsMemory(read, count - read), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("peer closed");
            read += n;
        }
    }

    /// <summary>Echoes every received byte back (used after a successful scripted handshake).</summary>
    public static async Task EchoUntilClosedAsync(Socket s, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await s.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                if (n == 0) break;
                int sent = 0;
                while (sent < n)
                    sent += await s.SendAsync(buffer.AsMemory(sent, n - sent), SocketFlags.None, ct).ConfigureAwait(false);
            }
        }
        catch { /* client gone */ }
    }
}
