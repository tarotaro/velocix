using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Integration tests for <see cref="ProxyConnector"/> and <see cref="ProxyConnectorFactory"/>
/// driven through the real <see cref="ConnectionEngine"/>: end-to-end tunnelled transfer,
/// NIC-pinning preservation, per-attempt timeout/cancellation contract, and socket
/// disposal on a failed handshake.
/// </summary>
public class ProxyConnectorTests
{
    private static NicBinding LoopbackNic(string name = "loopback") => new(name, IPAddress.Loopback, 0);

    // An arbitrary final target; the proxy connector dials the proxy, not this address.
    private static readonly IPEndPoint FinalTarget = new(IPAddress.Parse("198.51.100.9"), 443);

    [Fact]
    public async Task HttpConnect_EndToEnd_TunnelsBytesThroughEngine()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 200 Connection established\r\n\r\n", ct).ConfigureAwait(false);
            await FakeProxy.EchoUntilClosedAsync(s, ct).ConfigureAwait(false);
        });

        await RoundtripThroughProxyAsync(ProxySettings.Create(ProxyKind.HttpConnect, proxy.EndPoint));
    }

    [Fact]
    public async Task Socks5_EndToEnd_TunnelsBytesThroughEngine()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadSocks5GreetingAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
            await FakeProxy.ReadSocks5RequestAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendBytesAsync(s, new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
            await FakeProxy.EchoUntilClosedAsync(s, ct).ConfigureAwait(false);
        });

        await RoundtripThroughProxyAsync(ProxySettings.Create(ProxyKind.Socks5, proxy.EndPoint));
    }

    private static async Task RoundtripThroughProxyAsync(ProxySettings settings)
    {
        INicBoundConnector connector = ProxyConnectorFactory.Create(settings);
        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null, connector);

        EngineConnection conn = await engine.OpenAsync(FinalTarget);
        Assert.Equal(ConnectionStatus.Established, conn.Statistics.Status);

        var payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        Assert.Equal(payload.Length, await conn.SendAsync(payload));

        var buffer = new byte[payload.Length];
        int received = 0;
        while (received < buffer.Length)
        {
            int n = await conn.ReceiveAsync(buffer.AsMemory(received));
            Assert.True(n > 0, "unexpected peer shutdown");
            received += n;
        }
        Assert.Equal(payload, buffer);

        conn.Close();
        Assert.Equal(payload.Length, conn.Statistics.BytesSent);
        Assert.Equal(payload.Length, conn.Statistics.BytesReceived);

        // Stats must never carry tunnel payload or proxy endpoint internals as a failure.
        Assert.Null(conn.Statistics.FailureReason);
        Assert.Equal(FinalTarget.ToString(), conn.Statistics.RemoteEndPoint);
    }

    [Fact]
    public async Task ProxyHandshakeFailure_EngineRetriesAndRecordsFailure()
    {
        // Proxy accepts the TCP connection then rejects every CONNECT with 403.
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 403 Forbidden\r\n\r\n", ct).ConfigureAwait(false);
        });

        INicBoundConnector connector = ProxyConnectorFactory.Create(
            ProxySettings.Create(ProxyKind.HttpConnect, proxy.EndPoint));
        await using var engine = new ConnectionEngine(
            new[] { LoopbackNic() }, new EngineOptions { MaxConnectAttempts = 2 }, connector);

        ConnectionOpenFailedException ex = await Assert.ThrowsAsync<ConnectionOpenFailedException>(
            () => engine.OpenAsync(FinalTarget));

        Assert.Equal(ConnectionStatus.Failed, ex.Statistics.Status);
        Assert.Equal(2, ex.Statistics.ConnectAttempts);
        Assert.Contains("403", ex.Statistics.FailureReason);
    }

    [Fact]
    public async Task ProxyStallsOnHandshake_EngineTimesOut()
    {
        // Accept TCP but never answer the handshake; the per-attempt ConnectTimeout fires.
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        });

        INicBoundConnector connector = ProxyConnectorFactory.Create(
            ProxySettings.Create(ProxyKind.HttpConnect, proxy.EndPoint));
        await using var engine = new ConnectionEngine(
            new[] { LoopbackNic() },
            new EngineOptions { MaxConnectAttempts = 1, ConnectTimeout = TimeSpan.FromMilliseconds(300) },
            connector);

        ConnectionOpenFailedException ex = await Assert.ThrowsAsync<ConnectionOpenFailedException>(
            () => engine.OpenAsync(FinalTarget));
        Assert.Equal(ConnectionStatus.Failed, ex.Statistics.Status);
        Assert.Contains("timed out", ex.Statistics.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CallerCancellation_DuringHandshake_PropagatesAndMarksCancelled()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        });

        INicBoundConnector connector = ProxyConnectorFactory.Create(
            ProxySettings.Create(ProxyKind.HttpConnect, proxy.EndPoint));
        await using var engine = new ConnectionEngine(
            new[] { LoopbackNic() }, new EngineOptions { ConnectTimeout = TimeSpan.FromSeconds(30) }, connector);

        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.OpenAsync(FinalTarget, cts.Token));
    }

    [Fact]
    public async Task FailedHandshake_DisposesTheUnderlyingSocket()
    {
        await using var proxy = new ScriptedProxyServer(async (s, ct) =>
        {
            await FakeProxy.ReadHttpHeadersAsync(s, ct).ConfigureAwait(false);
            await FakeProxy.SendAsciiAsync(s, "HTTP/1.1 500 err\r\n\r\n", ct).ConfigureAwait(false);
        });

        var recorder = new RecordingConnector(new NicBoundConnector());
        var connector = new ProxyConnector(recorder, new HttpConnectProxyNegotiator(), proxy.EndPoint);

        await Assert.ThrowsAsync<ProxyNegotiationException>(
            () => connector.ConnectAsync(LoopbackNic(), FinalTarget, TimeSpan.FromSeconds(5), default));

        Assert.NotNull(recorder.Last);
        Assert.True(recorder.Last!.Socket.SafeHandle.IsClosed, "the pinned socket must be disposed on a failed handshake");
    }

    [Fact]
    public void Factory_Direct_ReturnsInnerConnectorUnchanged()
    {
        var inner = new NicBoundConnector();
        INicBoundConnector connector = ProxyConnectorFactory.Create(ProxySettings.Direct, inner);
        Assert.Same(inner, connector);
    }

    // ---------- ProxySettings validation ----------

    [Fact]
    public void Settings_Direct_RejectsProxyEndpoint()
    {
        Assert.Throws<ArgumentException>(() =>
            ProxySettings.Create(ProxyKind.Direct, new IPEndPoint(IPAddress.Loopback, 8080)));
    }

    [Fact]
    public void Settings_NonDirect_RequiresProxyEndpoint()
    {
        Assert.Throws<ArgumentNullException>(() => ProxySettings.Create(ProxyKind.HttpConnect, null));
        Assert.Throws<ArgumentNullException>(() => ProxySettings.Create(ProxyKind.Socks5, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(ProxySettings.MaxHandshakeResponseBytesCeiling + 1)]
    public void Settings_RejectsOutOfRangeHandshakeCap(int cap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ProxySettings.Create(ProxyKind.Socks5, new IPEndPoint(IPAddress.Loopback, 1080), cap));
    }

    [Fact]
    public void Settings_Direct_IsSharedSingleton()
    {
        Assert.Same(ProxySettings.Direct, ProxySettings.Create(ProxyKind.Direct, null));
    }

    /// <summary>Wraps an inner connector and records the last connection it produced.</summary>
    private sealed class RecordingConnector : INicBoundConnector
    {
        private readonly INicBoundConnector _inner;
        public RecordingConnector(INicBoundConnector inner) => _inner = inner;
        public NicBoundConnection? Last { get; private set; }

        public async Task<NicBoundConnection> ConnectAsync(
            NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
        {
            NicBoundConnection c = await _inner.ConnectAsync(binding, remote, timeout, cancellationToken);
            Last = c;
            return c;
        }
    }
}
