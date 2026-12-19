using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiLAN.Core.Net.Proxy;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Unit tests for the proxy handshake negotiators, driven against an in-process scripted
/// proxy over a real loopback socket pair. Covers the happy path, authentication refusal,
/// malformed and truncated replies, and the credential-non-leak guarantee.
/// </summary>
public class ProxyNegotiatorTests
{
    private static readonly IPEndPoint Target = new(IPAddress.Parse("203.0.113.7"), 443);
    private static readonly IPEndPoint TargetV6 = new(IPAddress.Parse("2001:db8::1"), 8443);

    // ---------- HTTP CONNECT ----------

    [Fact]
    public async Task HttpConnect_Success_SendsWellFormedRequestAndReturns()
    {
        string? seenRequest = null;
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            seenRequest = await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 200 Connection established\r\n\r\n", ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await new HttpConnectProxyNegotiator().NegotiateAsync(client, Target, default);

        Assert.NotNull(seenRequest);
        Assert.StartsWith("CONNECT 203.0.113.7:443 HTTP/1.1\r\n", seenRequest);
        Assert.Contains("Host: 203.0.113.7:443\r\n", seenRequest);
    }

    [Fact]
    public async Task HttpConnect_IPv6Target_BracketsAuthority()
    {
        string? seenRequest = null;
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            seenRequest = await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 200 OK\r\n\r\n", ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await new HttpConnectProxyNegotiator().NegotiateAsync(client, TargetV6, default);

        Assert.StartsWith("CONNECT [2001:db8::1]:8443 HTTP/1.1\r\n", seenRequest);
    }

    [Fact]
    public async Task HttpConnect_407_FailsWithStatusAndDoesNotLeakChallenge()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s,
                "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                "Proxy-Authenticate: Basic realm=\"super-secret-realm\"\r\n\r\n", ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new HttpConnectProxyNegotiator().NegotiateAsync(client, Target, default));

        Assert.Contains("407", ex.Message);
        Assert.DoesNotContain("super-secret-realm", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Basic", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpConnect_MalformedStatusLine_Fails()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "NOT-HTTP garbage\r\n\r\n", ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new HttpConnectProxyNegotiator().NegotiateAsync(client, Target, default));
        Assert.Contains("malformed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpConnect_OversizedHeaderWithoutTerminator_Fails()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            // Never send the terminating blank line; flood headers instead.
            var junk = "HTTP/1.1 200 OK\r\n" + new string('x', 4096) + "\r\n";
            await FakeProxy.SendAsciiAsync(s, junk, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, new string('y', 4096), ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new HttpConnectProxyNegotiator(maxResponseBytes: 256).NegotiateAsync(client, Target, default));
        Assert.Contains("exceeded", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpConnect_ProxyDisconnectsMidHandshake_Fails()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 200 OK\r\n", ct).ConfigureAwait(false); // no final CRLF
            s.Shutdown(SocketShutdown.Both);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new HttpConnectProxyNegotiator().NegotiateAsync(client, Target, default));
    }

    // ---------- SOCKS5 ----------

    [Fact]
    public async Task Socks5_Success_SendsConnectAndReturns()
    {
        byte[]? greeting = null;
        byte[]? request = null;
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            greeting = await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
            request = await FakeProxy.ReadSocks5RequestAsync(s, ct).ConfigureAwait(false);
            // Success reply, IPv4 bound address 0.0.0.0:0.
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await new Socks5ProxyNegotiator().NegotiateAsync(client, Target, default);

        Assert.Equal(new byte[] { 0x05, 0x01, 0x00 }, greeting);
        Assert.NotNull(request);
        Assert.Equal(0x05, request![0]);           // version
        Assert.Equal(0x01, request[1]);            // CONNECT
        Assert.Equal(0x01, request[3]);            // ATYP IPv4
        Assert.Equal(new byte[] { 203, 0, 113, 7 }, request[4..8]);
        Assert.Equal(443, (request[8] << 8) | request[9]);
    }

    [Fact]
    public async Task Socks5_IPv6Target_UsesAtyp4()
    {
        byte[]? request = null;
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
            request = await FakeProxy.ReadSocks5RequestAsync(s, ct).ConfigureAwait(false);
            // Success reply with IPv6 bound address.
            var reply = new byte[] { 0x05, 0x00, 0x00, 0x04 }.Concat(new byte[16]).Concat(new byte[] { 0, 0 }).ToArray();
            await FakeProxy.SendBytesAsync(s, reply, ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await new Socks5ProxyNegotiator().NegotiateAsync(client, TargetV6, default);

        Assert.Equal(0x04, request![3]); // ATYP IPv6
        Assert.Equal(16 + 4 + 2, request.Length);
    }

    [Fact]
    public async Task Socks5_NoAcceptableMethods_FailsWithoutCredential()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0xFF }, ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new Socks5ProxyNegotiator().NegotiateAsync(client, Target, default));
        Assert.Contains("no-authentication", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData((byte)0x02, "connection not allowed")]
    [InlineData((byte)0x05, "connection refused")]
    [InlineData((byte)0x03, "network unreachable")]
    public async Task Socks5_ConnectRefused_MapsReplyCode(byte rep, string expected)
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
            await FakeProxy.ReadSocks5RequestAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, rep, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new Socks5ProxyNegotiator().NegotiateAsync(client, Target, default));
        Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Socks5_BadVersionInMethodReply_Fails()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x04, 0x00 }, ct).ConfigureAwait(false); // wrong version
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        ProxyNegotiationException ex = await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => new Socks5ProxyNegotiator().NegotiateAsync(client, Target, default));
        Assert.Contains("version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Socks5_DomainBoundAddressReply_IsDrainedExactly()
    {
        // Proxy replies with ATYP=domain (0x03); the negotiator must consume the length-
        // prefixed name + port and leave the socket exactly at the tunnel stream.
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
            await FakeProxy.ReadSocks5RequestAsync(s, ct).ConfigureAwait(false);
            byte[] name = Encoding.ASCII.GetBytes("edge.example");
            var reply = new byte[] { 0x05, 0x00, 0x00, 0x03, (byte)name.Length }
                .Concat(name).Concat(new byte[] { 0x01, 0xBB }).ToArray();
            await FakeProxy.SendBytesAsync(s, reply, ct).ConfigureAwait(false);
            // Immediately follow with a tunnel byte to prove we did not over-read.
            await FakeProxy.SendBytesAsync(s, new byte[] { 0xAB }, ct).ConfigureAwait(false);
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        await new Socks5ProxyNegotiator().NegotiateAsync(client, Target, default);

        var tunnelByte = new byte[1];
        int n = await client.ReceiveAsync(tunnelByte, SocketFlags.None);
        Assert.Equal(1, n);
        Assert.Equal(0xAB, tunnelByte[0]);
    }

    // ---------- cancellation ----------

    [Fact]
    public async Task Negotiate_CallerCancellation_PropagatesWhileProxyStalls()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); // never reply
        });

        using Socket client = await ConnectAsync(proxy.EndPoint);
        using var cts = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new HttpConnectProxyNegotiator().NegotiateAsync(client, Target, cts.Token));
    }

    private static async Task<Socket> ConnectAsync(IPEndPoint endPoint)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(endPoint);
        return socket;
    }
}
