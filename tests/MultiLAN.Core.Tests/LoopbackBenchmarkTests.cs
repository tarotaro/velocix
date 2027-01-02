using System.Net;
using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Exercises the real socket data path and per-connection accounting over loopback,
/// so transfer/stat mechanics are verified without physical NICs. (Egress-NIC pinning
/// via IP_UNICAST_IF is skipped on loopback and must be verified on Windows hardware.)
/// </summary>
public class LoopbackBenchmarkTests
{
    [Fact]
    public async Task WeightedBidirectionalRun_RecordsUploadRetransmissionsPerSelectedNic()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var slow = new NicBinding("slow", IPAddress.Loopback, 0);
        var fast = new NicBinding("fast", IPAddress.Loopback, 0);
        // Every connection must be established for the exact counts below. On the real clock a busy
        // thread pool can hold a connection task back past the deadline, so the deadline fires
        // once all 8 uploads and 8 downloads have connected.
        var clock = new FakeTimeProvider();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var connector = new DeadlineOnceConnected(16, () => clock.Advance(TimeSpan.FromSeconds(2)));
        var benchmark = new MultiNicBenchmark(connector, new CurrentProcessResourceProbe(),
            sampleRetransmittedBytes: _ => 17u, deadlineTimeProvider: clock);
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1", Port = sink.Port, DurationSeconds = 2, ConnectionCount = 8,
            ConnectTimeout = TimeSpan.FromSeconds(60),
            Strategy = MultiLAN.Core.Balancing.LoadBalancingStrategy.WeightedByLinkSpeed,
            LinkSpeeds = new Dictionary<NicBinding, long> { [slow] = 1_000_000_000, [fast] = 3_000_000_000 },
        };

        var legs = await benchmark.RunBidirectionalAsync([slow, fast], options, source.Port, watchdog.Token);
        foreach (var leg in legs)
        {
            Assert.Equal(new[] { 2, 6 }, leg.PerNic.Select(n => n.ConnectionsPlanned));
            Assert.Equal(new[] { 2, 6 }, leg.PerNic.Select(n => n.ConnectionsEstablished));
            Assert.All(leg.PerNic, n => Assert.Empty(n.Errors));
        }
        var upload = legs.Single(l => l.Direction == BenchmarkDirection.Upload);
        Assert.Equal(new long?[] { 34, 102 }, upload.PerNic.Select(n => n.ObservedRetransmittedBytes));
        Assert.Equal(136L, upload.ObservedRetransmittedBytes);
        var download = legs.Single(l => l.Direction == BenchmarkDirection.Download);
        Assert.Null(download.ObservedRetransmittedBytes);
    }

    /// <summary>Connects over loopback and ends the run when the expected number are connected.</summary>
    private sealed class DeadlineOnceConnected(int expected, Action fireDeadline) : INicBoundConnector
    {
        private readonly NicBoundConnector _loopback = new(false);
        private int _connected;

        public async Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            var connection = await _loopback.ConnectAsync(binding, remote, timeout, cancellationToken);
            // Fired here, not from the test method: its continuation would need a free pool thread.
            if (Interlocked.Increment(ref _connected) == expected) fireDeadline();
            return connection;
        }
    }

    [Theory]
    [InlineData(null, null, null, 0)]
    [InlineData(0L, 0L, 0L, 2)]
    [InlineData(4294967295L, 7L, 4294967302L, 2)]
    [InlineData(null, 11L, 11L, 1)]
    public async Task FinalUploadSamples_CountEachOpenSocketOnce(long? first, long? second,
        long? expectedBytes, int expectedCount)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var samples = new ConcurrentQueue<long?>(new[] { first, second });
        var seen = new ConcurrentDictionary<Socket, bool>();
        uint? Sample(Socket socket)
        {
            Assert.False(socket.SafeHandle.IsClosed);
            Assert.True(seen.TryAdd(socket, true));
            Assert.True(samples.TryDequeue(out var value));
            return (uint?)value;
        }

        var benchmark = new MultiNicBenchmark(new NicBoundConnector(false), new CurrentProcessResourceProbe(), Sample);
        // A zero-length send finishes each upload immediately, independently of the deadline.
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port,
            DurationSeconds = 30, ConnectionCount = 2, BufferSizeBytes = 0 };
        var result = await benchmark.RunAsync(new[] { new NicBinding("loopback", IPAddress.Loopback, 0) }, options);
        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors);
        Assert.Equal(2, nic.ConnectionsEstablished);
        Assert.Equal(2, seen.Count);
        Assert.Equal(expectedCount, nic.RetransmissionObservations);
        Assert.Equal(expectedBytes, nic.ObservedRetransmittedBytes);
        Assert.Equal(expectedCount, result.RetransmissionObservations);
        Assert.Equal(expectedBytes, result.ObservedRetransmittedBytes);
    }

    private sealed class SlowConnect(int uploadPort, bool holdUpload, bool holdDownload) : INicBoundConnector
    {
        private readonly NicBoundConnector _loopback = new(false);
        public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (remote.Port == uploadPort ? holdUpload : holdDownload)
            {
                Pending.TrySetResult();
                return ScriptedConnector.HangAsync(cancellationToken);
            }
            return _loopback.ConnectAsync(binding, remote, timeout, cancellationToken);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Bidirectional_DeadlineReportsEachUnconnectedDirection(bool holdUpload, bool holdDownload)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var benchmark = new MultiNicBenchmark(new SlowConnect(sink.Port, holdUpload, holdDownload));
        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, DurationSeconds = 2, ConnectionCount = 1 };
        var results = await benchmark.RunBidirectionalAsync(nics, options, source.Port).WaitAsync(TimeSpan.FromSeconds(20));
        foreach (var result in results)
        {
            var nic = Assert.Single(result.PerNic);
            Assert.Equal("loopback", nic.NicName);
            if (result.Direction == BenchmarkDirection.Upload ? holdUpload : holdDownload)
            {
                Assert.Equal(0, nic.ConnectionsEstablished);
                Assert.Equal(0, result.TotalTransferredBytes);
                Assert.Contains("No connection established", Assert.Single(nic.Errors));
                Assert.Equal(0, nic.ConnectionsFailed); // stopped by the deadline, not by an error
            }
            else
            {
                Assert.Equal(1, nic.ConnectionsEstablished);
                Assert.True(result.TotalTransferredBytes > 0);
                Assert.Empty(nic.Errors);
            }
        }
    }

    [Fact]
    public async Task Bidirectional_CallerCancellationWhileConnecting_Propagates()
    {
        var connector = new SlowConnect(9, true, true);
        using var stop = new CancellationTokenSource();
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = 9, DurationSeconds = 60, ConnectionCount = 1 };
        var run = new MultiNicBenchmark(connector).RunBidirectionalAsync(
            new[] { new NicBinding("loopback", IPAddress.Loopback, 0) }, options, 10, stop.Token);
        await connector.Pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Bidirectional_TransfersBothWaysDuringOneWindow()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(false));
        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, DurationSeconds = 3, ConnectionCount = 1 };
        var run = benchmark.RunBidirectionalAsync(nics, options, source.Port);
        while (!run.IsCompleted && (sink.BytesReceived == 0 || source.BytesSent == 0))
            await Task.Delay(10);
        long sent = source.BytesSent;
        long received = sink.BytesReceived;
        var results = await run;
        Assert.True(sent > 0 && received > 0);
        Assert.True(source.BytesSent > sent && sink.BytesReceived > received);
        var up = results.Single(r => r.Direction == BenchmarkDirection.Upload);
        var down = results.Single(r => r.Direction == BenchmarkDirection.Download);
        Assert.Equal(up.StartedAtUtc, down.StartedAtUtc);
        Assert.Equal(up.DurationSeconds, down.DurationSeconds);
        Assert.True(up.TotalBytesSent > 0 && down.TotalBytesReceived > 0);
        Assert.Equal(0, up.TotalBytesReceived);
        Assert.Equal(0, down.TotalBytesSent);
        Assert.All(results, r => Assert.Empty(Assert.Single(r.PerNic).Errors));
        Assert.All(results, r => Assert.Equal(0, r.TotalConnectionsFailed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bidirectional_ClosesBothSocketsOnSourceEofOrCancellation(bool cancel)
    {
        using var sink = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        using var source = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = ((IPEndPoint)sink.LocalEndpoint).Port,
            DurationSeconds = 60, ConnectionCount = 1 };
        var benchmark = new MultiNicBenchmark(new NicBoundConnector(false));
        var run = benchmark.RunBidirectionalAsync(new[] { new NicBinding("loopback", IPAddress.Loopback, 0) },
            options, ((IPEndPoint)source.LocalEndpoint).Port, stop.Token);
        using var upload = await sink.AcceptTcpClientAsync(timeout.Token);
        using var download = await source.AcceptTcpClientAsync(timeout.Token);
        var downloadStream = download.GetStream();
        var drain = upload.GetStream().CopyToAsync(Stream.Null, timeout.Token);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else
        {
            download.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
            var results = await run.WaitAsync(timeout.Token);
            var failed = results.Single(r => r.Direction == BenchmarkDirection.Download);
            Assert.Contains(Assert.Single(failed.PerNic).Errors, e => e.Contains("closed before the deadline"));
            // Established and still failed; the upload it stopped is not a failure of its own.
            Assert.Equal(1, failed.TotalConnectionsEstablished);
            Assert.Equal(1, failed.TotalConnectionsFailed);
            Assert.Equal(0, results.Single(r => r.Direction == BenchmarkDirection.Upload).TotalConnectionsFailed);
        }
        await drain;
        Assert.Equal(0, await downloadStream.ReadAsync(new byte[1], timeout.Token));
    }

    [Fact]
    public async Task TcpSink_ReceivesBytes_FromNicBoundConnector()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var binding = new NicBinding("loopback", IPAddress.Loopback, 0);
        var connector = new NicBoundConnector(applyUnicastInterface: false);
        var remote = new IPEndPoint(IPAddress.Loopback, sink.Port);

        using NicBoundConnection conn = await connector.ConnectAsync(binding, remote, TimeSpan.FromSeconds(5));
        Assert.True(conn.Socket.Connected);

        var payload = new byte[65536];
        long total = 0;
        for (int i = 0; i < 16; i++)
            total += await conn.Socket.SendAsync(payload, System.Net.Sockets.SocketFlags.None);

        conn.Socket.Shutdown(System.Net.Sockets.SocketShutdown.Both);

        // Allow the sink to drain.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.BytesReceived < total && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(total, sink.BytesReceived);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1500)] // longer than the measurement: a deadline on the real clock would end with 0 connections
    public async Task Benchmark_RunsAndReportsPerConnectionTransfer_OverLoopback(int connectDelayMs)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 4,
            DurationSeconds = 1,
            ConnectTimeout = TimeSpan.FromSeconds(60), // real time: keep it out of the way
            Strategy = LoadBalancingStrategy.RoundRobin,
        };

        // The deadline also caps connecting, so on the real clock a busy runner could reach it with
        // few or no connections established (VELO-23). Fire it once every connection has sent data.
        var clock = new FakeTimeProvider();
        var io = new DeadlineOnceAllTransferred(BenchmarkDirection.Upload, options.ConnectionCount,
            () => clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds)));
        // Hang prevention only: cancels the caller's token, so the run ends with a failure.
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var benchmark = new MultiNicBenchmark(new DelayedConnector(TimeSpan.FromMilliseconds(connectDelayMs)),
            new CurrentProcessResourceProbe(), socketIo: io, deadlineTimeProvider: clock);
        BenchmarkResult result = await benchmark.RunAsync(nics, options, watchdog.Token);

        // The whole plan is reported, and every connection is established and its SEND
        // transfer is measured: the total is exactly what the sockets accepted.
        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors);
        Assert.Equal(BenchmarkDirection.Upload, result.Direction);
        Assert.Equal(options.ConnectionCount, nic.ConnectionsPlanned);
        Assert.Equal(options.ConnectionCount, nic.ConnectionsEstablished);
        Assert.Equal(options.ConnectionCount, io.BytesBySocket.Count);
        Assert.All(io.BytesBySocket.Values, bytes => Assert.True(bytes > 0));
        Assert.Equal(io.BytesBySocket.Values.Sum(), nic.BytesSent);
        Assert.Equal(0, nic.BytesReceived);
        Assert.True(result.TotalMbitsPerSecond > 0);
    }

    [Fact]
    public async Task TcpSource_StreamsBytes_ToNicBoundConnector()
    {
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();

        var binding = new NicBinding("loopback", IPAddress.Loopback, 0);
        var connector = new NicBoundConnector(applyUnicastInterface: false);
        var remote = new IPEndPoint(IPAddress.Loopback, source.Port);

        using NicBoundConnection conn = await connector.ConnectAsync(binding, remote, TimeSpan.FromSeconds(5));
        Assert.True(conn.Socket.Connected);

        var buffer = new byte[65536];
        long received = 0;
        for (int i = 0; i < 16; i++)
        {
            int n = await conn.Socket.ReceiveAsync(buffer, System.Net.Sockets.SocketFlags.None);
            if (n <= 0) break;
            received += n;
        }

        Assert.True(received > 0, "expected the source to stream some bytes");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1500)] // longer than the measurement: a deadline on the real clock would end with 0 connections
    public async Task Benchmark_Download_RunsAndReportsPerConnectionReceive_OverLoopback(int connectDelayMs)
    {
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = source.Port,
            ConnectionCount = 4,
            DurationSeconds = 1,
            ConnectTimeout = TimeSpan.FromSeconds(60), // real time: keep it out of the way
            Strategy = LoadBalancingStrategy.RoundRobin,
            Direction = BenchmarkDirection.Download,
        };

        // The deadline also caps connecting, so on the real clock a busy runner could reach it with
        // no connection established. Fire it once every connection has received data instead.
        var clock = new FakeTimeProvider();
        var io = new DeadlineOnceAllTransferred(BenchmarkDirection.Download, options.ConnectionCount,
            () => clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds)));
        // Hang prevention only. It cancels the caller's token, so it ends the run with a failure
        // even if the deadline itself stops reaching the connections.
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        int sampleCalls = 0;
        var benchmark = new MultiNicBenchmark(new DelayedConnector(TimeSpan.FromMilliseconds(connectDelayMs)),
            new CurrentProcessResourceProbe(), _ => (uint)Interlocked.Increment(ref sampleCalls), io, clock);
        BenchmarkResult result = await benchmark.RunAsync(nics, options, watchdog.Token);

        Assert.Equal(0, sampleCalls);
        Assert.Null(result.ObservedRetransmittedBytes);
        Assert.Equal(0, result.RetransmissionObservations);
        var nic = Assert.Single(result.PerNic);

        // The whole plan is reported, and every connection is established and its RECEIVE
        // transfer is measured: the total is exactly what the sockets returned.
        Assert.Empty(nic.Errors);
        Assert.Equal(BenchmarkDirection.Download, result.Direction);
        Assert.Equal(options.ConnectionCount, nic.ConnectionsPlanned);
        Assert.Equal(options.ConnectionCount, nic.ConnectionsEstablished);
        Assert.Equal(options.ConnectionCount, io.BytesBySocket.Count);
        Assert.All(io.BytesBySocket.Values, bytes => Assert.True(bytes > 0));
        Assert.Equal(io.BytesBySocket.Values.Sum(), nic.BytesReceived);
        Assert.Equal(0, nic.BytesSent);
        Assert.Equal(nic.BytesReceived, nic.TransferredBytes);
        Assert.Equal(nic.BytesReceived, result.TotalBytesReceived);
        Assert.True(result.TotalMbitsPerSecond > 0);
        Assert.Contains("read", result.MeasurementBasis);
    }

    /// <summary>Really connects over loopback, after a delay that stands in for a busy runner.</summary>
    private sealed class DelayedConnector(TimeSpan delay) : INicBoundConnector
    {
        private readonly NicBoundConnector _loopback = new(false);

        public async Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return await _loopback.ConnectAsync(binding, remote, timeout, cancellationToken);
        }
    }

    /// <summary>
    /// Real socket I/O that reports when the expected number of sockets have transferred data in
    /// <paramref name="direction"/>. A transfer the other way is not performed or counted: it fails its connection.
    /// </summary>
    private sealed class DeadlineOnceAllTransferred(BenchmarkDirection direction, int expected,
        Action onAllTransferred) : ISocketTransfer
    {
        private readonly SocketTransfer _socketIo = new();
        private int _transferring;

        public ConcurrentDictionary<Socket, long> BytesBySocket { get; } = new();

        /// <summary>The token the run passes to its transfers; set before the callback runs.</summary>
        public CancellationToken RunToken { get; private set; }

        public async ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken)
        {
            RequireDirection(BenchmarkDirection.Upload);
            return Record(socket, await _socketIo.SendAsync(socket, payload, cancellationToken), cancellationToken);
        }

        public async ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
        {
            RequireDirection(BenchmarkDirection.Download);
            return Record(socket, await _socketIo.ReceiveAsync(socket, buffer, cancellationToken), cancellationToken);
        }

        private void RequireDirection(BenchmarkDirection actual)
        {
            if (actual != direction)
                throw new InvalidOperationException($"Expected only {direction} transfers, but got {actual}.");
        }

        private int Record(Socket socket, int bytes, CancellationToken cancellationToken)
        {
            if (bytes <= 0) return bytes;
            // Each socket has one transfer at a time, so only its first one can add the entry.
            if (BytesBySocket.TryAdd(socket, bytes))
            {
                if (Interlocked.Increment(ref _transferring) == expected)
                {
                    RunToken = cancellationToken;
                    onAllTransferred();
                }
            }
            else
            {
                BytesBySocket[socket] += bytes;
            }
            return bytes;
        }
    }

    [Fact]
    public async Task Benchmark_CallerCancellation_PropagatesOperationCanceledException()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 2,
            DurationSeconds = 60, // far longer than the test: only caller cancellation ends the run
            Strategy = LoadBalancingStrategy.RoundRobin,
        };

        var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // Caller cancellation is not a completed measurement: it must propagate,
        // not be converted into a normal partial result.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => { await benchmark.RunAsync(nics, options, cts.Token); });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1500)] // longer than the measurement: a deadline on the real clock would end with 0 connections
    public async Task Benchmark_DurationElapsed_ReturnsNormalPartialResult(int connectDelayMs)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 2,
            DurationSeconds = 1,
            ConnectTimeout = TimeSpan.FromSeconds(60), // real time: keep it out of the way
            Strategy = LoadBalancingStrategy.RoundRobin,
        };

        var clock = new FakeTimeProvider();
        var allSending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var io = new DeadlineOnceAllTransferred(BenchmarkDirection.Upload, options.ConnectionCount,
            allSending.SetResult);
        // Hang prevention only: cancels the caller's token, so the run ends with a failure.
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var benchmark = new MultiNicBenchmark(new DelayedConnector(TimeSpan.FromMilliseconds(connectDelayMs)),
            new CurrentProcessResourceProbe(), socketIo: io, deadlineTimeProvider: clock);
        Task<BenchmarkResult> run = benchmark.RunAsync(nics, options, watchdog.Token);
        await Task.WhenAny(allSending.Task, run);

        // Advancing the clock cancels the run's token synchronously. Record the states and assert
        // after the run has ended, so a failure here cannot leave it running.
        var lastMoment = TimeSpan.FromMilliseconds(1);
        clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds) - lastMoment);
        bool stoppedEarly = io.RunToken.IsCancellationRequested;
        clock.Advance(lastMoment);
        bool stoppedAtDeadline = io.RunToken.IsCancellationRequested;
        bool callerCancelled = watchdog.IsCancellationRequested;

        // The deadline, not the caller, ends the run, and it returns a result instead of throwing.
        BenchmarkResult result = await run;
        var nic = Assert.Single(result.PerNic);
        Assert.Empty(nic.Errors);
        Assert.False(stoppedEarly, "the run was stopped before its deadline");
        Assert.True(stoppedAtDeadline, "the deadline did not stop the run");
        Assert.False(callerCancelled, "the watchdog stopped the run");

        Assert.Equal(options.ConnectionCount, nic.ConnectionsPlanned);
        Assert.Equal(options.ConnectionCount, nic.ConnectionsEstablished);
        Assert.Equal(options.ConnectionCount, io.BytesBySocket.Count);
        Assert.Equal(io.BytesBySocket.Values.Sum(), result.TotalBytesSent);
    }

    [Fact]
    public async Task Benchmark_HangingConnect_IsStoppedByTheDurationDeadline()
    {
        // A connector that never completes on its own: only the token handed to
        // ConnectAsync can stop it. The duration deadline must cap connect
        // establishment too, so the run cannot outlive its measurement window.
        var connector = new ScriptedConnector
        {
            Script = (_, _, ct) => ScriptedConnector.HangAsync(ct),
        };

        var nics = new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = 9, // never dialed: the scripted connector hangs before any I/O
            ConnectionCount = 2,
            DurationSeconds = 1,
            Strategy = LoadBalancingStrategy.RoundRobin,
            ConnectTimeout = TimeSpan.FromSeconds(60), // longer than the duration: only the deadline can stop the hang
        };

        var benchmark = new MultiNicBenchmark(connector);
        Task<BenchmarkResult> run = benchmark.RunAsync(nics, options);

        Task completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(run, completed); // without the deadline-capped connect this would hang forever

        BenchmarkResult result = await run; // duration expiry is a normal partial result
        Assert.Equal(0, result.TotalBytesSent);
        Assert.All(result.PerNic, nic =>
        {
            Assert.Equal(0, nic.ConnectionsEstablished);
            Assert.Empty(nic.Errors);
            Assert.Equal(0, nic.ConnectionsFailed);
        });
    }

    private static readonly NicBinding[] TwoNics =
    {
        new("A", IPAddress.Loopback, 1),
        new("B", IPAddress.Loopback, 2),
    };

    [Fact]
    public async Task Benchmark_CountsFailedConnectionsPerNic()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        // Round robin plans A,B,A,B,A,B: A loses two of its three connections, B none.
        var connector = new ScriptedConnector
        {
            Script = (nic, attempt, _) => nic.NicName == "A" && attempt <= 2 ? ScriptedConnector.Refused() : null,
        };
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, ConnectionCount = 6, DurationSeconds = 2 };

        BenchmarkResult result = await new MultiNicBenchmark(connector).RunAsync(TwoNics, options);

        Assert.Equal(new[] { 3, 3 }, result.PerNic.Select(n => n.ConnectionsPlanned));
        Assert.Equal(new[] { 2, 0 }, result.PerNic.Select(n => n.ConnectionsFailed));
        Assert.Equal(new[] { 2, 0 }, result.PerNic.Select(n => n.Errors.Count));
        Assert.Equal(2, result.TotalConnectionsFailed);
    }

    [Fact]
    public async Task Benchmark_ConnectTimeoutBeforeTheDeadline_IsAFailure()
    {
        // NicBoundConnector reports its own timeout as OperationCanceledException too.
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var connector = new ScriptedConnector { Script = (_, _, _) => ScriptedConnector.HangAsync(connectTimeout.Token) };
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = 9, ConnectionCount = 2, DurationSeconds = 60 };

        BenchmarkResult result = await new MultiNicBenchmark(connector).RunAsync(TwoNics, options)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { 1, 1 }, result.PerNic.Select(n => n.ConnectionsFailed));
        Assert.Equal(0, result.TotalConnectionsEstablished);
    }

    [Fact]
    public async Task Benchmark_ResetAfterEstablishment_IsAFailure()
    {
        using var peer = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = ((IPEndPoint)peer.LocalEndpoint).Port,
            ConnectionCount = 1, DurationSeconds = 60, Direction = BenchmarkDirection.Download };
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ScriptedConnector { OnRealConnectEstablished = _ => connected.TrySetResult() };
        Task<BenchmarkResult> run = new MultiNicBenchmark(connector).RunAsync(
            new[] { new NicBinding("loopback", IPAddress.Loopback, 0) }, options);

        using (var accepted = await peer.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(30)))
        {
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(30)); // reset the transfer, not the connect
            accepted.LingerState = new System.Net.Sockets.LingerOption(true, 0); // close with RST
        }

        BenchmarkResult result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, result.TotalConnectionsEstablished); // planned - established would say 0
        Assert.Equal(1, result.TotalConnectionsFailed);
    }

    [Fact]
    public async Task Bidirectional_CountsFailuresInTheirOwnDirectionAndNic()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var connector = new RefuseOn("B", source.Port);
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, ConnectionCount = 2, DurationSeconds = 60 };

        var results = await new MultiNicBenchmark(connector).RunBidirectionalAsync(TwoNics, options, source.Port)
            .WaitAsync(TimeSpan.FromSeconds(30));

        var up = results.Single(r => r.Direction == BenchmarkDirection.Upload);
        var down = results.Single(r => r.Direction == BenchmarkDirection.Download);
        Assert.Equal(new[] { 0, 0 }, up.PerNic.Select(n => n.ConnectionsFailed));
        Assert.Equal(new[] { 0, 1 }, down.PerNic.Select(n => n.ConnectionsFailed));
        Assert.Equal(0, up.TotalConnectionsFailed);
        Assert.Equal(1, down.TotalConnectionsFailed);
    }

    /// <summary>Refuses one NIC on one remote port; everything else really connects.</summary>
    private sealed class RefuseOn(string nicName, int port) : INicBoundConnector
    {
        private readonly NicBoundConnector _loopback = new(false);

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken) =>
            binding.NicName == nicName && remote.Port == port
                ? ScriptedConnector.Refused()
                : _loopback.ConnectAsync(binding, remote, timeout, cancellationToken);
    }
}
