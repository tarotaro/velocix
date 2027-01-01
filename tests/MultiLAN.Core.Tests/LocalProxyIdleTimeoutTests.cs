using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy.Server;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-292: the proxy's idle limit belongs to the tunnel, not to each direction. Each case runs
/// on the NIC-pinned ("accelerated") and the unbound ("direct") upstream, over loopback only.
/// </summary>
public class LocalProxyIdleTimeoutTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(1.5);
    // VELO-305: the proxy rightly closes a tunnel when the test itself stalls for the whole limit, and
    // a busy CI runner can stall for over 1.5 s. Cases that must not be cut get a limit above that.
    private static readonly TimeSpan TransferIdle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Active = TimeSpan.FromSeconds(6.5); // well past TransferIdle
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    // VELO-311: bounded wait for the active-count decrement that follows the completion notify.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    /// <summary>One proxied tunnel: <see cref="Client"/> -> proxy -> <see cref="Origin"/>.</summary>
    private sealed class Tunnel : IAsyncDisposable
    {
        private readonly TaskCompletionSource<ProxyConnectionRecord> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ConnectionEngine? _engine;

        public LocalProxyServer Proxy { get; private set; } = null!;
        public Socket Client { get; private set; } = null!;
        public Socket Origin { get; private set; } = null!;
        public Task<ProxyConnectionRecord> Record => _done.Task.WaitAsync(Limit);

        public static async Task<Tunnel> OpenAsync(bool accelerated, TimeSpan? idle)
        {
            var t = new Tunnel();
            var bindings = new[] { new NicBinding("nicA", IPAddress.Loopback, 0) };
            t._engine = new ConnectionEngine(bindings);
            t.Proxy = new LocalProxyServer(
                LocalProxyOptions.Create(new IPEndPoint(IPAddress.Loopback, 0), idleTimeout: idle), t._engine,
                listen => new DestinationPolicy(new DestinationPolicyOptions
                {
                    Bindings = bindings,
                    ProxyListenEndPoint = listen,
                    UseBuiltInExclusions = !accelerated, // the built-in loopback exclusion selects the direct path
                }));
            t.Proxy.ConnectionCompleted += r => t._done.TrySetResult(r);
            t.Proxy.Start();

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            t.Client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await t.Client.ConnectAsync(t.Proxy.ListenEndPoint);
            await t.Client.SendAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{port} HTTP/1.1\r\n\r\n"));
            t.Origin = await listener.AcceptSocketAsync().WaitAsync(Limit);

            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                Assert.Equal(1, await t.Client.ReceiveAsync(one).WaitAsync(Limit));
                head.Append((char)one[0]);
            }
            Assert.StartsWith("HTTP/1.1 200", head.ToString(), StringComparison.Ordinal);
            return t;
        }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            Origin?.Dispose();
            if (Proxy is not null) await Proxy.DisposeAsync();
            if (_engine is not null) await _engine.DisposeAsync();
        }
    }

    /// <summary>Sends 1 KiB per tick for <see cref="Active"/>, then FIN. Returns the bytes sent.</summary>
    private static async Task<long> TrickleAsync(Socket from)
    {
        var chunk = new byte[1024];
        long sent = 0;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            sent += await from.SendAsync(chunk);
            if (sw.Elapsed >= Active) break;
            await Task.Delay(Tick);
        }
        from.Shutdown(SocketShutdown.Send); // right after the last send: no idle wait before the FIN
        return sent;
    }

    /// <summary>Reads until FIN. A proxy that cuts the tunnel shows up as a reset or a short count.</summary>
    private static async Task<long> DrainAsync(Socket to)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        for (int n; (n = await to.ReceiveAsync(buffer).WaitAsync(Limit)) > 0;) total += n;
        return total;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiveOnly_LongerThanIdleLimit_IsNotCut(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, TransferIdle);
        Task<long> received = DrainAsync(t.Client);
        long sent = await TrickleAsync(t.Origin);
        Assert.Equal(sent, await received);
        t.Client.Shutdown(SocketShutdown.Send);

        ProxyConnectionRecord rec = await t.Record;
        Assert.Equal(accelerated ? "accelerated" : "direct", rec.Route);
        Assert.Equal(sent, rec.BytesDown);
        Assert.Equal(0, rec.BytesUp);
        Assert.Null(rec.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendOnly_LongerThanIdleLimit_IsNotCut(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, TransferIdle);
        Task<long> received = DrainAsync(t.Origin);
        long sent = await TrickleAsync(t.Client);
        Assert.Equal(sent, await received);
        t.Origin.Shutdown(SocketShutdown.Send);

        ProxyConnectionRecord rec = await t.Record;
        Assert.Equal(sent, rec.BytesUp);
        Assert.Equal(0, rec.BytesDown);
        Assert.Null(rec.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothDirectionsSilent_IsClosedAtTheLimit_AndTheReasonIsRecorded(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, Idle);
        // Traffic halfway through restarts the limit for the whole tunnel.
        await Task.Delay(Idle / 2);
        var silent = Stopwatch.StartNew();
        await t.Client.SendAsync(new byte[10]);

        ProxyConnectionRecord rec = await t.Record;
        Assert.True(silent.Elapsed >= Idle - TimeSpan.FromMilliseconds(50), $"closed after only {silent.Elapsed}");
        Assert.Equal(LocalProxyServer.IdleTimeoutError, rec.Error);
        Assert.Equal(10, rec.BytesUp);
        // VELO-311: ConnectionCompleted is raised from HandleAsync's finally, but the active count
        // is decremented in RunAsync's finally afterwards, so the decrement can still be in flight
        // when the record arrives. Wait a bounded time for it instead of reading the count once.
        int active = t.Proxy.Snapshot().Active;
        var settle = Stopwatch.StartNew();
        while (active != 0 && settle.Elapsed < Settle)
        {
            await Task.Delay(Tick);
            active = t.Proxy.Snapshot().Active;
        }
        Assert.Equal(0, active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HalfClose_ResponseLongerThanIdleLimit_ArrivesInFull(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, TransferIdle);
        await t.Client.SendAsync(new byte[100]);
        t.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(100, await DrainAsync(t.Origin)); // the FIN reached the origin

        Task<long> received = DrainAsync(t.Client);
        long sent = await TrickleAsync(t.Origin);
        Assert.Equal(sent, await received);

        ProxyConnectionRecord rec = await t.Record;
        Assert.Equal(sent, rec.BytesDown);
        Assert.Null(rec.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HalfClosedThenSilent_IsStillClosedAtTheLimit(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, Idle);
        t.Client.Shutdown(SocketShutdown.Send);

        Assert.Equal(LocalProxyServer.IdleTimeoutError, (await t.Record).Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProxyStop_EndsTheTunnelPromptly_WithoutAnIdleReason(bool accelerated)
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated, TimeSpan.FromMinutes(5));
        var sw = Stopwatch.StartNew();
        await t.Proxy.DisposeAsync();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"stop took {sw.Elapsed}");
        Assert.Null((await t.Record).Error);
    }

    [Fact]
    public async Task NoIdleLimit_SilentTunnelStaysOpen()
    {
        await using Tunnel t = await Tunnel.OpenAsync(accelerated: true, idle: null);
        await Task.Delay(Idle + Idle);

        await t.Origin.SendAsync(new byte[] { 42 });
        var one = new byte[1];
        Assert.Equal(1, await t.Client.ReceiveAsync(one).WaitAsync(Limit));
        Assert.Equal(42, one[0]);
    }
}
