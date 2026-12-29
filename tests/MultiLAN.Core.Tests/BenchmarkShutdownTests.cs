using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Benchmark;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-163: benchmark source/sink shutdown must release every accepted connection and
/// wait for its transfer task to finish. A stopped iteration therefore leaves final byte
/// counters, clients that observe the disconnect, and no work or sockets outliving
/// DisposeAsync — including when shutdown overlaps with accepts.
/// </summary>
public class BenchmarkShutdownTests
{
    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10);
        }
        return true;
    }

    /// <summary>
    /// Drains the client side until the server's release is observable. "eof" (read 0)
    /// is the clean disconnect the fix guarantees for every accepted connection;
    /// "reset" means the connection ended abruptly (only acceptable for a connection the
    /// listener dropped before accepting it); "hang" is the VELO-163 leak symptom — the
    /// server left the socket behind and the client never sees the disconnect.
    /// </summary>
    private static async Task<string> ObserveServerReleaseAsync(TcpClient client, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[8192];
        try
        {
            int received;
            do
            {
                received = await client.Client.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            }
            while (received != 0);
            return "eof";
        }
        catch (OperationCanceledException) { return "hang"; }
        catch (SocketException) { return "reset"; }
        catch (ObjectDisposedException) { return "reset"; }
    }

    /// <summary>
    /// Disposes with a deadline: completing the shutdown is part of the contract, so a
    /// deadlock must fail the test here instead of hanging the suite (VELO-163 review).
    /// Exceptions DisposeAsync throws still propagate.
    /// </summary>
    private static async Task DisposeWithDeadlineAsync(IAsyncDisposable endpoint, TimeSpan timeout)
    {
        var dispose = endpoint.DisposeAsync().AsTask();
        Task completed = await Task.WhenAny(dispose, Task.Delay(timeout));
        if (!ReferenceEquals(completed, dispose))
            throw new TimeoutException($"DisposeAsync did not complete within {timeout.TotalSeconds:0} s (possible deadlock).");
        await dispose;
    }

    [Fact]
    public async Task TcpSink_Dispose_ReleasesEveryConnection_AndFinalizesCounters()
    {
        var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var connections = new List<TcpClient>();
        var started = false;
        try
        {
            const int clientCount = 4;
            for (int i = 0; i < clientCount; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, sink.Port);
                connections.Add(client);
            }

            // Push data on every connection so the sink has live drain tasks to release.
            var payload = new byte[64 * 1024];
            Random.Shared.NextBytes(payload);
            foreach (var client in connections)
                await client.GetStream().WriteAsync(payload);

            // Wait until every uploaded byte is accounted for: stopping only once
            // BytesReceived covers the clients' total proves all connections were
            // processed before shutdown, not merely that some data arrived (review).
            long uploaded = (long)payload.Length * clientCount;
            Assert.True(await WaitForAsync(() => sink.BytesReceived == uploaded, TimeSpan.FromSeconds(5)),
                $"expected the sink to account for all {uploaded} uploaded bytes before shutdown");

            started = true;
            await DisposeWithDeadlineAsync(sink, TimeSpan.FromSeconds(10));

            // The counter contract is measured at the return point itself: take the
            // snapshot before observing the clients' disconnect (review).
            long settled = sink.BytesReceived;

            // Every client must observe the sink releasing its side as a clean EOF.
            foreach (var client in connections)
                Assert.Equal("eof", await ObserveServerReleaseAsync(client, TimeSpan.FromSeconds(5)));

            // The counter stays final: data a client keeps sending after shutdown must
            // not move it.
            try { await connections[0].Client.SendAsync(payload, SocketFlags.None); }
            catch (SocketException) { } // a reset after the full close is expected client-side
            catch (ObjectDisposedException) { }
            await Task.Delay(250);
            Assert.Equal(settled, sink.BytesReceived);
        }
        finally
        {
            foreach (var client in connections) client.Dispose();
            // Stop only when the first stop was never started. After a started-but-
            // timed-out stop, a second DisposeAsync would wait on the same stuck
            // accept loop forever and hide the original timeout in CI (review).
            if (!started) await DisposeWithDeadlineAsync(sink, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task TcpSource_Dispose_ReleasesEveryConnection_AndFinalizesCounters()
    {
        var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();
        var connections = new List<TcpClient>();
        var started = false;
        try
        {
            const int clientCount = 4;
            for (int i = 0; i < clientCount; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, source.Port);
                connections.Add(client);
            }

            // Confirm every connection is streaming before shutdown: the first read on
            // each client proves its source-side task is live with data in flight.
            var buffer = new byte[64 * 1024];
            using var readDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            foreach (var client in connections)
            {
                int n = await client.Client.ReceiveAsync(buffer, SocketFlags.None, readDeadline.Token);
                Assert.True(n > 0, "expected the source to stream data on every connection");
            }

            started = true;
            await DisposeWithDeadlineAsync(source, TimeSpan.FromSeconds(10));

            // Snapshot at the return point, before observing the disconnect (review).
            long settled = source.BytesSent;

            foreach (var client in connections)
                Assert.Equal("eof", await ObserveServerReleaseAsync(client, TimeSpan.FromSeconds(5)));

            await Task.Delay(250);
            Assert.Equal(settled, source.BytesSent);
        }
        finally
        {
            foreach (var client in connections) client.Dispose();
            // Only stop when the first stop was never started (review — see the sink
            // test for the full rationale on the started-but-timed-out path).
            if (!started) await DisposeWithDeadlineAsync(source, TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(true)]  // TcpSource: shutdown racing the accepts of a download peer.
    [InlineData(false)] // TcpSink: shutdown racing the accepts of an upload peer.
    public async Task ConnectDisposeRaces_EveryClientObservesTheDisconnect(bool useSource)
    {
        // VELO-163 regression: a connection accepted just before shutdown used to be
        // handed to Task.Run(..., ct), which could cancel before the handler started —
        // the socket was never disposed and the client never observed the disconnect.
        // TCP connect can finish while the peer is still in the listener backlog.
        // Stop from the last accept, before its handler is scheduled, so all clients
        // belong to the server and the last handler starts with cancellation requested.
        const int rounds = 5;
        const int clientsPerRound = 5;

        for (int round = 0; round < rounds; round++)
        {
            IAsyncDisposable endpoint = useSource
                ? new TcpSource(IPAddress.Loopback, 0)
                : new TcpSink(IPAddress.Loopback, 0);
            var stop = new Lazy<Task>(() => DisposeWithDeadlineAsync(endpoint, TimeSpan.FromSeconds(10)));
            var allAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int accepted = 0;
            void OnAccepted()
            {
                if (++accepted == clientsPerRound)
                {
                    _ = stop.Value;
                    allAccepted.SetResult();
                }
            }

            int port;
            if (endpoint is TcpSource source)
            {
                source.Start(OnAccepted);
                port = source.Port;
            }
            else
            {
                var sink = (TcpSink)endpoint;
                sink.Start(OnAccepted);
                port = sink.Port;
            }

            var connections = new List<TcpClient>();
            try
            {
                for (int i = 0; i < clientsPerRound; i++)
                {
                    var client = new TcpClient();
                    connections.Add(client);
                    await client.ConnectAsync(IPAddress.Loopback, port);
                }

                await allAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await stop.Value;
                foreach (var client in connections)
                    Assert.Equal("eof", await ObserveServerReleaseAsync(client, TimeSpan.FromSeconds(2)));
            }
            finally
            {
                foreach (var client in connections) client.Dispose();
                await stop.Value;
            }
        }
    }
}
