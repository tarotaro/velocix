using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-169 regression tests: when the measurement deadline — or a bidirectional run torn
/// down by a sibling failure — cancels an in-flight socket operation, the Windows runtime
/// can surface the abort as a raw <see cref="SocketException"/> (Winsock 995,
/// <see cref="SocketError.OperationAborted"/>) instead of an
/// <see cref="OperationCanceledException"/>. Observed once on the VELO-114 / PR #94
/// Windows integration-candidate run, where it landed in the per-NIC errors of a
/// successful download transfer and failed
/// <c>ProcessResourceUsageTests.Benchmark_FailedObservation_KeepsTheTransferResult</c>.
/// The native race itself cannot be reproduced cross-platform, so these tests inject the
/// abort at the <see cref="ISocketTransfer"/> seam over real loopback connections and pin
/// both sides of the distinction: a cancellation-caused abort is the normal partial
/// result, while a pre-deadline failure, a non-abort error at the deadline and caller
/// cancellation keep their conventional handling.
/// </summary>
public class BenchmarkCancellationAbortTests
{
    private static NicBinding LoopbackNic() => new("loopback", IPAddress.Loopback, 0);

    private static MultiNicBenchmark Benchmark(ISocketTransfer socketIo, TimeProvider? deadlineTimeProvider = null) =>
        new(new NicBoundConnector(applyUnicastInterface: false), new CurrentProcessResourceProbe(),
            socketIo: socketIo, deadlineTimeProvider: deadlineTimeProvider);

    /// <summary>
    /// Stands in for the transfer-phase socket operations: every operation blocks until
    /// the run's own cancellation fires, then throws <see cref="AbortError"/> instead of
    /// the OperationCanceledException the runtime would normally produce — the raw Winsock
    /// abort (995 by default) Windows can surface when the deadline aborts an in-flight
    /// operation. The connection itself is real, so establishment and accounting run
    /// through the production path.
    /// </summary>
    private sealed class DeadlineAbortIo : ISocketTransfer
    {
        public SocketError AbortError { get; init; } = SocketError.OperationAborted;

        private int _aborts;

        /// <summary>Operations that ended with the synthetic abort instead of a cancellation.</summary>
        public int AbortCount => Volatile.Read(ref _aborts);

        /// <summary>
        /// Completes after the first transfer operation has registered its cancellation.
        /// Tests can then trigger cancellation with the operation already pending.
        /// </summary>
        public TaskCompletionSource TransferStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes after the send leg has registered its cancellation. A bidirectional run
        /// shares one deadline across both legs, so its test waits for
        /// <see cref="SendStarted"/> and <see cref="ReceiveStarted"/> together before firing
        /// the deadline — neither leg may still be connecting or setting up.
        /// </summary>
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes after the receive leg has registered its cancellation (see <see cref="SendStarted"/>).</summary>
        public TaskCompletionSource ReceiveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken)
            => BlockThenAbortAsync(cancellationToken, SendStarted);

        public ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
            => BlockThenAbortAsync(cancellationToken, ReceiveStarted);

        private async ValueTask<int> BlockThenAbortAsync(CancellationToken cancellationToken, TaskCompletionSource started)
        {
            Task pendingTransfer = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            TransferStarted.TrySetResult();
            started.TrySetResult();
            try
            {
                await pendingTransfer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _aborts);
                throw new SocketException((int)AbortError);
            }
            throw new InvalidOperationException("The blocking delay should have been cancelled first.");
        }
    }

    /// <summary>
    /// Fails every transfer operation immediately with a fixed socket error — no I/O and
    /// no cancellation involved, i.e. a failure that happens before the deadline.
    /// </summary>
    private sealed class ImmediateFailureIo : ISocketTransfer
    {
        public SocketError Error { get; init; } = SocketError.OperationAborted;

        private int _failures;

        public int FailureCount => Volatile.Read(ref _failures);

        public ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken) => Fail();
        public ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken) => Fail();

        private ValueTask<int> Fail()
        {
            Interlocked.Increment(ref _failures);
            return ValueTask.FromException<int>(new SocketException((int)Error));
        }
    }

    /// <summary>Blocks until the caller cancels, then throws the raw Winsock abort instead of the OperationCanceledException.</summary>
    private static async Task<NicBoundConnection> AbortOnCancelAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the deadline as expected — fall through to the raw abort.
        }
        throw new SocketException((int)SocketError.OperationAborted);
    }

    [Fact]
    public async Task Upload_DeadlineAbortsTransferWithRawWinsockAbort_ResultStaysNormal()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var io = new DeadlineAbortIo();
        var clock = new FakeTimeProvider();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 1,
            DurationSeconds = 1,
        };
        var run = Benchmark(io, clock).RunAsync(new[] { LoopbackNic() }, options, watchdog.Token);

        // Let the real connection reach its pending send before firing the internal deadline.
        // On the real clock a 1-second duration could expire during connect or setup on a slow
        // runner, so no operation ever registers its cancellation wait and AbortCount stays 0.
        Task first = await Task.WhenAny(io.TransferStarted.Task, run).WaitAsync(watchdog.Token);
        if (first == run)
            await run; // Preserve any early benchmark exception in the test output.
        Assert.True(io.TransferStarted.Task.IsCompletedSuccessfully, "The upload completed before sending.");
        clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds));
        BenchmarkResult result = await run.WaitAsync(watchdog.Token);

        Assert.Equal(1, io.AbortCount); // the injected raw abort really reached the run
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(1, nic.ConnectionsEstablished);
        Assert.Empty(nic.Errors); // the cancellation-caused 995 abort is not a transfer error
    }

    [Fact]
    public async Task Download_DeadlineAbortsTransferWithRawWinsockAbort_ResultStaysNormal()
    {
        // The direction the VELO-114 Windows run actually failed in.
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();
        var io = new DeadlineAbortIo();
        var clock = new FakeTimeProvider();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = source.Port,
            ConnectionCount = 1,
            DurationSeconds = 1,
            Direction = BenchmarkDirection.Download,
        };
        var run = Benchmark(io, clock).RunAsync(new[] { LoopbackNic() }, options, watchdog.Token);

        // Let the real connection reach its pending receive before firing the internal deadline.
        Task first = await Task.WhenAny(io.TransferStarted.Task, run).WaitAsync(watchdog.Token);
        if (first == run)
            await run; // Preserve any early benchmark exception in the test output.
        Assert.True(io.TransferStarted.Task.IsCompletedSuccessfully, "The download completed before receiving.");
        clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds));
        BenchmarkResult result = await run.WaitAsync(watchdog.Token);

        Assert.Equal(1, io.AbortCount);
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(1, nic.ConnectionsEstablished);
        Assert.Empty(nic.Errors);
    }

    [Fact]
    public async Task Bidirectional_DeadlineAbortsBothLegsWithRawWinsockAbort_ResultStaysNormal()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var io = new DeadlineAbortIo();
        var clock = new FakeTimeProvider();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 1,
            DurationSeconds = 1,
        };
        var run = Benchmark(io, clock).RunBidirectionalAsync(
            new[] { LoopbackNic() }, options, source.Port, watchdog.Token);

        // Both legs share one deadline, so fire it only once send and receive have each
        // registered their cancellation wait. On the real clock the 1-second duration could
        // expire before either leg reached its pending operation on a slow runner, leaving
        // AbortCount below 2.
        Task bothStarted = Task.WhenAll(io.SendStarted.Task, io.ReceiveStarted.Task);
        Task first = await Task.WhenAny(bothStarted, run).WaitAsync(watchdog.Token);
        if (first == run)
            await run; // Preserve any early benchmark exception in the test output.
        Assert.True(bothStarted.IsCompletedSuccessfully, "The bidirectional run completed before both legs received.");
        clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds));
        IReadOnlyList<BenchmarkResult> results = await run.WaitAsync(watchdog.Token);

        Assert.Equal(2, io.AbortCount); // both legs abort at the shared deadline
        Assert.Equal(2, results.Count);
        foreach (var result in results)
        {
            var nic = Assert.Single(result.PerNic);
            Assert.Equal(1, nic.ConnectionsEstablished);
            Assert.Empty(nic.Errors);
        }
    }

    [Fact]
    public async Task Connect_DeadlineAbortsEstablishmentWithRawWinsockAbort_ResultStaysNormal()
    {
        // The deadline caps connect establishment too, so the same race exists there: a
        // raw 995 from the cancelled connect must stay the normal partial result, like
        // the OperationCanceledException case pinned by
        // LoopbackBenchmarkTests.Benchmark_HangingConnect_IsStoppedByTheDurationDeadline.
        var benchmark = new MultiNicBenchmark(
            new ScriptedConnector { Script = (_, _, ct) => AbortOnCancelAsync(ct) },
            new CurrentProcessResourceProbe());

        BenchmarkResult result = await benchmark.RunAsync(
            new[] { LoopbackNic() },
            new BenchmarkOptions
            {
                Host = "127.0.0.1",
                Port = 9, // never dialed: the scripted connector aborts before any I/O
                ConnectionCount = 1,
                DurationSeconds = 1,
                ConnectTimeout = TimeSpan.FromSeconds(60), // longer than the duration: only the deadline can end the wait
            })
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(0, result.TotalBytesSent);
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(0, nic.ConnectionsEstablished);
        Assert.Empty(nic.Errors);
    }

    [Fact]
    public async Task RawAbort_BeforeAnyCancellation_IsStillReportedAsAnError()
    {
        // A failure before the deadline is a transfer failure, whatever its error code:
        // the conventional error handling must not change.
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var io = new ImmediateFailureIo { Error = SocketError.OperationAborted };
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // The clock never advances, so the deadline cannot fire before the injected failure.
        // On the real clock a busy runner could use up the 1-second duration while still
        // connecting: the run then ended normally with no transfer and FailureCount stayed 0.
        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 1,
            DurationSeconds = 1,
            ConnectTimeout = TimeSpan.FromSeconds(60), // real time: keep it out of the way too
        };
        BenchmarkResult result = await Benchmark(io, new FakeTimeProvider()).RunAsync(
            new[] { LoopbackNic() }, options, watchdog.Token);

        Assert.Equal(1, io.FailureCount);
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(1, nic.ConnectionsEstablished); // the connect succeeded; the transfer failed
        Assert.Equal(0, nic.BytesSent);
        Assert.Contains("SocketException", Assert.Single(nic.Errors));
    }

    [Fact]
    public async Task NonAbortSocketError_AtTheDeadline_IsStillReportedAsAnError()
    {
        // Only the cancellation-induced abort is absorbed: another socket error that
        // happens at the deadline keeps the conventional error handling (no blanket
        // suppression of deadline-time errors).
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var io = new DeadlineAbortIo { AbortError = SocketError.ConnectionReset };
        var clock = new FakeTimeProvider();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // real time: hang prevention only

        var options = new BenchmarkOptions
        {
            Host = "127.0.0.1",
            Port = sink.Port,
            ConnectionCount = 1,
            DurationSeconds = 1,
            ConnectTimeout = TimeSpan.FromSeconds(60), // real time: keep it out of the way too
        };
        var run = Benchmark(io, clock).RunAsync(new[] { LoopbackNic() }, options, watchdog.Token);

        // Fire the deadline only once the send is pending. On the real clock a slow connect
        // could use up the 1-second duration: the run then ended normally with no transfer,
        // so the reset was never injected and AbortCount stayed 0.
        Task first = await Task.WhenAny(io.TransferStarted.Task, run).WaitAsync(watchdog.Token);
        if (first == run)
            await run; // Preserve any early benchmark exception in the test output.
        Assert.True(io.TransferStarted.Task.IsCompletedSuccessfully, "The upload completed before sending.");
        clock.Advance(TimeSpan.FromSeconds(options.DurationSeconds));
        BenchmarkResult result = await run.WaitAsync(watchdog.Token);

        Assert.Equal(1, io.AbortCount); // the injected reset really reached the run
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(1, nic.ConnectionsEstablished);
        string resetMessage = new SocketException((int)SocketError.ConnectionReset).Message;
        Assert.Equal("SocketException: " + resetMessage, Assert.Single(nic.Errors));
    }

    [Fact]
    public async Task CallerCancellation_WithRawAbortLeak_StillPropagatesOperationCanceledException()
    {
        // Caller cancellation is not a completed measurement: even when the cancellation
        // surfaces as a raw 995 abort, the run must propagate OperationCanceledException
        // instead of returning a normal partial result.
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var io = new DeadlineAbortIo();

        var benchmark = Benchmark(io);
        using var cts = new CancellationTokenSource(); // no timer: the cancel is synchronized with the transfer below
        var options = new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, ConnectionCount = 1, DurationSeconds = 60 };

        var runTask = benchmark.RunAsync(new[] { LoopbackNic() }, options, cts.Token);
        var run = runTask.WaitAsync(TimeSpan.FromSeconds(20)); // hang-prevention cap on the final await

        // Cancel only once the transfer phase has actually begun (connection established and
        // the transfer operation entered). A fixed timer instead could fire during the connect
        // phase on a slow runner: the run would still throw OperationCanceledException, but no
        // raw abort is ever injected and AbortCount stays 0 — the VELO-244 Windows CI flake.
        bool transferStarted;
        try
        {
            await io.TransferStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            transferStarted = true;
        }
        catch (TimeoutException)
        {
            transferStarted = false;
        }

        // Cancel the caller token on every path, the transfer-start timeout included:
        // WaitAsync only cuts the wait short and never notifies the CTS, so without this
        // cancel the run could linger until its 60-second measurement deadline after the
        // test has already moved on.
        cts.Cancel();

        // Reclaim the underlying run with a bounded wait so no benchmark outlives the test.
        // The outcome is classified by the assertions below, so a fault here is swallowed.
        await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(20)));

        // The transfer-start timeout itself stays a test failure.
        Assert.True(transferStarted, "The transfer phase never started within the 20-second wait window.");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await run.ConfigureAwait(false));

        Assert.Equal(1, io.AbortCount); // the raw abort leaked and was not turned into a result
    }
}
