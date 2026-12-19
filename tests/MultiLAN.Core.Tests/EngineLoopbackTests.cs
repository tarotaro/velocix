using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Real-socket loopback integration tests for the engine data path: transfer accounting,
/// echo roundtrip, receive cancellation and operation timeouts. (Egress-NIC pinning via
/// IP_UNICAST_IF cannot be verified on loopback — see ADR 0002/0003 and the real-machine
/// acceptance gate.)
/// </summary>
public class EngineLoopbackTests
{
    private static NicBinding LoopbackNic(string name = "loopback") => new(name, IPAddress.Loopback, 0);

    [Fact]
    public async Task Engine_TransfersBytes_StatsAndSinkAgree()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        await using var engine = new ConnectionEngine(new[] { LoopbackNic("nic-1"), LoopbackNic("nic-2") },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin });

        var remote = new IPEndPoint(IPAddress.Loopback, sink.Port);
        IReadOnlyList<EngineConnection> opened = await engine.OpenManyAsync(2, remote);
        Assert.Equal(2, opened.Count);

        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);
        long totalSent = 0;
        foreach (EngineConnection c in opened)
            for (int i = 0; i < 2; i++)
                totalSent += await c.SendAsync(payload);

        foreach (EngineConnection c in opened) c.Close();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < totalSent && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(totalSent, stats.TotalBytesSent);
        Assert.Equal(totalSent, sink.BytesReceived);
        Assert.Equal(2, stats.PerNic.Count); // the two distinct loopback "NICs"
        Assert.Equal(totalSent, stats.PerNic.Sum(n => n.BytesSent));
        Assert.Equal(2, stats.Closed);
    }

    [Fact]
    public async Task Engine_EchoRoundtrip_RecordsBytesInBothDirections()
    {
        await using var echo = new LoopbackEchoServer();
        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null);

        EngineConnection conn = await engine.OpenAsync(new IPEndPoint(IPAddress.Loopback, echo.Port));

        var payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        int sent = await conn.SendAsync(payload);
        Assert.Equal(payload.Length, sent);

        var buffer = new byte[payload.Length];
        int received = 0;
        while (received < buffer.Length)
        {
            int n = await conn.ReceiveAsync(buffer.AsMemory(received));
            Assert.True(n > 0, "unexpected peer shutdown");
            received += n;
        }
        Assert.Equal(payload, buffer);

        Assert.Equal(payload.Length, conn.Statistics.BytesSent);
        Assert.Equal(payload.Length, conn.Statistics.BytesReceived);

        conn.Close();
        Assert.Equal(ConnectionStatus.Closed, conn.Statistics.Status);
        Assert.NotNull(conn.Statistics.EndedAtUtc);
    }

    [Fact]
    public async Task Engine_ReceiveCancelled_AbortsAndMarksCancelled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); // the kernel completes the handshake; nothing is ever sent
        var remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);

        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null);
        EngineConnection conn = await engine.OpenAsync(remote);

        using var cts = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => { await conn.ReceiveAsync(new byte[1024], cts.Token); });

        Assert.True(conn.IsClosed);
        Assert.Equal(ConnectionStatus.Cancelled, conn.Statistics.Status);
        Assert.Equal("receive cancelled", conn.Statistics.FailureReason);
    }

    [Fact]
    public async Task Engine_ReceiveOperationTimeout_ThrowsTimeoutAndMarksFailed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);

        await using var engine = new ConnectionEngine(new[] { LoopbackNic() },
            new EngineOptions { OperationTimeout = TimeSpan.FromMilliseconds(300) });
        EngineConnection conn = await engine.OpenAsync(remote);

        TimeoutException ex = await Assert.ThrowsAsync<TimeoutException>(
            async () => { await conn.ReceiveAsync(new byte[1024]); });

        Assert.Contains("receive timed out", ex.Message);
        Assert.True(conn.IsClosed);
        Assert.Equal(ConnectionStatus.Failed, conn.Statistics.Status);
        Assert.Contains("receive timed out", conn.Statistics.FailureReason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    public async Task SendUpTo_NeverSendsMoreThanMaxBytes(long maxBytes)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null);
        await using var conn = await engine.OpenAsync(new IPEndPoint(IPAddress.Loopback, sink.Port));

        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);

        long sent = await conn.SendUpToAsync(payload, maxBytes);

        Assert.Equal(maxBytes, sent);
        Assert.Equal(maxBytes, conn.Statistics.BytesSent);

        // The sink must see exactly maxBytes — not the chunk-rounded-up total that a
        // naive "send the whole payload until the target is reached" loop produces.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < maxBytes && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(maxBytes, sink.BytesReceived);
    }

    [Fact]
    public async Task Close_RacingWithPendingReceive_FinalizesOnceAsClosed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); // the kernel completes the handshake; nothing is ever sent
        var remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);

        await using var engine = new ConnectionEngine(new[] { LoopbackNic() }, null);
        EngineConnection conn = await engine.OpenAsync(remote);

        Task<int> pendingReceive = conn.ReceiveAsync(new byte[1024]); // no data will ever arrive
        conn.Close(); // concurrent finalization: shuts down and disposes under the pending receive

        // The pending operation must not hang; the closer's finalization must stand.
        Task completed = await Task.WhenAny(pendingReceive, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(ReferenceEquals(completed, pendingReceive), "the pending receive did not complete after Close()");
        try
        {
            await pendingReceive;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // Expected: the socket was shut down/disposed underneath the pending receive.
        }

        Assert.True(conn.IsClosed);
        Assert.Equal(ConnectionStatus.Closed, conn.Statistics.Status); // exactly-once finalization
        Assert.Null(conn.Statistics.FailureReason);                    // the closer's result stands

        // Once closed, further operations are rejected.
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => { await conn.SendAsync(new byte[1]); });
    }
}

/// <summary>Accepts loopback connections and echoes every received byte back.</summary>
internal sealed class LoopbackEchoServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public LoopbackEchoServer() : this(IPAddress.Loopback) { }

    public LoopbackEchoServer(IPAddress bindAddress)
    {
        _listener = new TcpListener(bindAddress, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket socket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => EchoAsync(socket), _cts.Token);
            }
        }
        catch (Exception) { /* listener stopped or cancelled */ }
    }

    private static async Task EchoAsync(Socket socket)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            using (socket)
            {
                while (true)
                {
                    int n = await socket.ReceiveAsync(buffer, SocketFlags.None).ConfigureAwait(false);
                    if (n == 0) break;
                    int sent = 0;
                    while (sent < n)
                        sent += await socket.SendAsync(buffer.AsMemory(sent, n - sent), SocketFlags.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) { /* client gone */ }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
