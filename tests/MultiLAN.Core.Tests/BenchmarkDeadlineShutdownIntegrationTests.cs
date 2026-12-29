using System.Diagnostics;
using System.Net;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;
using Xunit.Abstractions;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-163 × VELO-169 integration regression: a bidirectional real-socket loopback run —
/// MultiNicBenchmark client against a TcpSink (upload peer) and a TcpSource (download peer)
/// — in which the measurement deadline and the source/sink shutdown are close together.
/// Each test pins one end condition (normal deadline exit, external caller cancellation,
/// peer-side error) and, for all of them, the combined shutdown contract: the transfer run
/// ends and every connection is released (DisposeAsync completes and the byte counters are
/// final) under a deadline — never a hang.
///
/// The raw Winsock 995 abort that VELO-169 absorbs is a Windows-runtime race that cannot be
/// produced on demand from a cross-platform host, so its injection-side coverage stays with
/// the ISocketTransfer seam tests in BenchmarkCancellationAbortTests. This file exercises
/// the combined behaviour over real sockets only.
///
/// False-pass detections (independent review, hardened 2026-12-28): a normal exit that ends
/// significantly earlier than the deadline did not exercise the deadline path (duration
/// floor in NormalExit_...), and a proximity round in which communication was never
/// established verifies nothing (flow wait + established/bytes assertions in
/// DeadlineProximity_...). The margins and the pre-shutdown flow wait are sized so slow
/// environments fail on the failure side instead of passing vacuously or flaking.
///
/// Cleanup uses one flag per endpoint (set immediately before each DisposeAsync call): a
/// dispose that was started but timed out must not be started again by the cleanup path —
/// that would wait on the same stuck shutdown and mask the original failure (same rule as
/// BenchmarkShutdownTests).
/// </summary>
public class BenchmarkDeadlineShutdownIntegrationTests
{
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(20);

    private readonly ITestOutputHelper _output;

    public BenchmarkDeadlineShutdownIntegrationTests(ITestOutputHelper output) => _output = output;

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
    /// Disposes with a deadline: completing the shutdown is part of the contract, so a
    /// deadlock must fail the test here instead of hanging the suite (VELO-163).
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

    /// <summary>
    /// Pins the counter contract at the DisposeAsync return point: the value read
    /// immediately after the return must not move afterwards (VELO-163).
    /// </summary>
    private async Task AssertCounterFinalAsync(string name, Func<long> read)
    {
        long settled = read();
        await Task.Delay(250);
        Assert.Equal(settled, read());
        _output.WriteLine($"{name} final counter: {settled}");
    }

    private static IReadOnlyList<NicBinding> LoopbackNics() =>
        new[] { new NicBinding("loopback", IPAddress.Loopback, 0) };

    [Fact]
    public async Task NormalExit_DeadlineThenImmediateShutdown_ReleasesEveryConnection()
    {
        var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();
        var sourceStopped = false;
        var sinkStopped = false;
        try
        {
            // Condition 1 (normal exit): the deadline ends the measurement first; the
            // shutdown follows immediately, while the endpoints' connection tasks are
            // still winding down from the in-flight transfers.
            const int durationSeconds = 2;
            var options = new BenchmarkOptions
            {
                Host = "127.0.0.1", Port = sink.Port, DurationSeconds = durationSeconds, ConnectionCount = 4,
            };
            var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));

            var results = await benchmark
                .RunBidirectionalAsync(LoopbackNics(), options, source.Port)
                .WaitAsync(RunTimeout);

            var up = results.Single(r => r.Direction == BenchmarkDirection.Upload);
            var down = results.Single(r => r.Direction == BenchmarkDirection.Download);
            Assert.True(up.TotalBytesSent > 0, "expected the upload direction to transfer during the window");
            Assert.True(down.TotalBytesReceived > 0, "expected the download direction to transfer during the window");
            Assert.All(results, r => Assert.Empty(Assert.Single(r.PerNic).Errors));

            // Detection (independent review): a normal exit that ended significantly
            // earlier than the deadline did not exercise the deadline path — this test
            // would pass vacuously. The deadline can only end the run at or after
            // DurationSeconds (CancelAfter is armed just before the clock starts, so a
            // few microseconds below are possible); the 10% margin absorbs timer slop
            // without admitting earlier exits. Slow environments only make elapsed grow,
            // so this floor cannot fail spuriously.
            Assert.True(up.DurationSeconds >= durationSeconds * 0.9,
                $"normal exit ended after {up.DurationSeconds:0.##} s of a {durationSeconds} s window — the deadline did not end the run");
            Assert.True(down.DurationSeconds >= durationSeconds * 0.9,
                $"normal exit ended after {down.DurationSeconds:0.##} s of a {durationSeconds} s window — the deadline did not end the run");

            sourceStopped = true;
            await DisposeWithDeadlineAsync(source, DisposeTimeout);
            sinkStopped = true;
            await DisposeWithDeadlineAsync(sink, DisposeTimeout);

            await AssertCounterFinalAsync("source.BytesSent", () => source.BytesSent);
            await AssertCounterFinalAsync("sink.BytesReceived", () => sink.BytesReceived);
        }
        finally
        {
            if (!sourceStopped) await DisposeWithDeadlineAsync(source, DisposeTimeout);
            if (!sinkStopped) await DisposeWithDeadlineAsync(sink, DisposeTimeout);
        }
    }

    [Fact]
    public async Task ExternalCancellation_ImmediateShutdown_ReleasesEveryConnection()
    {
        var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();
        var sourceStopped = false;
        var sinkStopped = false;
        try
        {
            // Condition 2 (external cancellation): the caller cancels mid-transfer, well
            // before the deadline. The cancellation must propagate (not be absorbed as a
            // normal result — the VELO-169 catch is scoped to the run's own cancellation),
            // and the shutdown that follows immediately must still release every
            // connection under the deadline.
            var options = new BenchmarkOptions
            {
                Host = "127.0.0.1", Port = sink.Port, DurationSeconds = 30, ConnectionCount = 4,
            };
            using var stop = new CancellationTokenSource();
            var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
            var run = benchmark.RunBidirectionalAsync(LoopbackNics(), options, source.Port, stop.Token);

            bool flowed = await WaitForAsync(
                () => sink.BytesReceived > 0 && source.BytesSent > 0, TimeSpan.FromSeconds(10));
            Assert.True(flowed, "expected both directions to transfer before the external cancellation");

            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => run.WaitAsync(RunTimeout));

            sourceStopped = true;
            await DisposeWithDeadlineAsync(source, DisposeTimeout);
            sinkStopped = true;
            await DisposeWithDeadlineAsync(sink, DisposeTimeout);

            await AssertCounterFinalAsync("source.BytesSent", () => source.BytesSent);
            await AssertCounterFinalAsync("sink.BytesReceived", () => sink.BytesReceived);
        }
        finally
        {
            if (!sourceStopped) await DisposeWithDeadlineAsync(source, DisposeTimeout);
            if (!sinkStopped) await DisposeWithDeadlineAsync(sink, DisposeTimeout);
        }
    }

    [Fact]
    public async Task PeerError_SourceDisposesMidTransfer_ErrorRecorded_AndShutdownReleases()
    {
        var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        var source = new TcpSource(IPAddress.Loopback, 0);
        source.Start();
        var sourceStopped = false;
        var sinkStopped = false;
        try
        {
            // Condition 3 (peer-side error): the source shuts down mid-transfer, inside
            // the measurement window and well before the deadline. The client must record
            // it as a per-direction error (not a normal partial result, not an OCE), tear
            // down the sibling upload direction, and still finish; the remaining endpoint
            // must then release every connection under the deadline.
            // The window is deliberately far longer than the bounded flow wait below: on a
            // slow environment the deadline must never fire before the peer error, or the
            // condition under test would silently change (low-speed consideration).
            const int durationSeconds = 30;
            var options = new BenchmarkOptions
            {
                Host = "127.0.0.1", Port = sink.Port, DurationSeconds = durationSeconds, ConnectionCount = 4,
            };
            var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
            var run = benchmark.RunBidirectionalAsync(LoopbackNics(), options, source.Port);

            bool flowed = await WaitForAsync(
                () => sink.BytesReceived > 0 && source.BytesSent > 0, TimeSpan.FromSeconds(10));
            Assert.True(flowed, "expected both directions to transfer before the peer-side error");

            sourceStopped = true;
            await DisposeWithDeadlineAsync(source, DisposeTimeout); // the peer closes mid-transfer

            var results = await run.WaitAsync(RunTimeout);
            var up = results.Single(r => r.Direction == BenchmarkDirection.Upload);
            var down = results.Single(r => r.Direction == BenchmarkDirection.Download);
            var downNic = Assert.Single(down.PerNic);
            _output.WriteLine("peer-error recorded: " + string.Join(" | ", downNic.Errors));
            Assert.Contains(downNic.Errors, e => e.Contains("closed before the deadline"));
            Assert.True(down.TotalBytesReceived > 0,
                "bytes transferred before the peer error must stay accounted");
            Assert.True(up.TotalBytesSent > 0,
                "the sibling upload direction must keep its partial accounting");

            sinkStopped = true;
            await DisposeWithDeadlineAsync(sink, DisposeTimeout);

            await AssertCounterFinalAsync("source.BytesSent", () => source.BytesSent);
            await AssertCounterFinalAsync("sink.BytesReceived", () => sink.BytesReceived);
        }
        finally
        {
            if (!sourceStopped) await DisposeWithDeadlineAsync(source, DisposeTimeout);
            if (!sinkStopped) await DisposeWithDeadlineAsync(sink, DisposeTimeout);
        }
    }

    [Fact]
    public async Task DeadlineProximity_ShutdownInsideTheWindow_InvariantsHoldAndOutcomeRecorded()
    {
        const int rounds = 3;
        const int durationSeconds = 4; // window with headroom for slow-environment setup
        var shutdownBeforeDeadline = TimeSpan.FromMilliseconds(500);
        var flowWait = TimeSpan.FromSeconds(3);

        for (int round = 1; round <= rounds; round++)
        {
            var sink = new TcpSink(IPAddress.Loopback, 0);
            sink.Start();
            var source = new TcpSource(IPAddress.Loopback, 0);
            source.Start();
            // Ownership token for the two shutdown paths (scheduled vs. cleanup): whoever
            // wins the compare-exchange owns both endpoints, so a failed round never
            // starts a second stop over a started one.
            var shutdownStarted = 0;
            try
            {
                var options = new BenchmarkOptions
                {
                    Host = "127.0.0.1", Port = sink.Port, DurationSeconds = durationSeconds, ConnectionCount = 4,
                };
                var benchmark = new MultiNicBenchmark(new NicBoundConnector(applyUnicastInterface: false));
                var runStart = Stopwatch.GetTimestamp();
                var run = benchmark.RunBidirectionalAsync(LoopbackNics(), options, source.Port);

                // Detection (independent review): a round in which communication was never
                // established verifies nothing about the deadline≈shutdown race and would
                // pass vacuously. Waiting for flow before scheduling the shutdown keeps a
                // slow environment from degenerating into a round where the shutdown races
                // connection setup; if flow never appears within the wait, the round is
                // invalid and fails here instead of recording a vacuous result.
                bool flowed = await WaitForAsync(
                    () => sink.BytesReceived > 0 && source.BytesSent > 0, flowWait);
                Assert.True(flowed,
                    $"round {round}: communication was never established within {flowWait.TotalSeconds:0} s — a vacuous round cannot validate the deadline≈shutdown race");

                // The shutdown overlaps the last part of the measurement window: the target
                // is deadline − offset, measured from the actual run start (a slow environment
                // that consumed the offset fires it immediately — still at/near the deadline).
                // Whether the deadline or the shutdown lands first is scheduling-dependent,
                // so this test asserts the invariants (bounded completion, flow established,
                // full release, final counters) and records which end condition the round
                // produced.
                var shutdown = Task.Run(async () =>
                {
                    var target = TimeSpan.FromSeconds(durationSeconds) - shutdownBeforeDeadline;
                    var remaining = target - Stopwatch.GetElapsedTime(runStart);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
                    if (Interlocked.CompareExchange(ref shutdownStarted, 1, 0) != 0) return;
                    await Task.WhenAll(
                        DisposeWithDeadlineAsync(source, DisposeTimeout),
                        DisposeWithDeadlineAsync(sink, DisposeTimeout));
                });

                var results = await run.WaitAsync(RunTimeout);
                await shutdown; // the scenario's shutdown must complete within its own deadline

                Assert.Equal(2, results.Count);
                var up = results.Single(r => r.Direction == BenchmarkDirection.Upload);
                var down = results.Single(r => r.Direction == BenchmarkDirection.Download);
                Assert.True(Math.Max(up.DurationSeconds, down.DurationSeconds) < 10,
                    "the run must stay bounded even when the shutdown races the deadline");

                // Detection (independent review): the round must have established
                // communication in both directions — connections never established or no
                // bytes ever transferred make the observation vacuous.
                Assert.True(up.TotalConnectionsEstablished > 0 && down.TotalConnectionsEstablished > 0,
                    $"round {round}: no connection was ever established (up={up.TotalConnectionsEstablished}, down={down.TotalConnectionsEstablished})");
                Assert.True(up.TotalBytesSent > 0 && down.TotalBytesReceived > 0,
                    $"round {round}: no bytes were ever transferred (up={up.TotalBytesSent}, down={down.TotalBytesReceived})");

                string endCondition =
                    results.Any(r => r.PerNic.Any(n => n.Errors.Count > 0)) ? "peer-error" : "normal";
                _output.WriteLine(
                    $"round {round}: end={endCondition}, uploadBytes={up.TotalBytesSent}, " +
                    $"downloadBytes={down.TotalBytesReceived}, errors=[{string.Join("; ", results.SelectMany(r => r.PerNic).SelectMany(n => n.Errors))}]");

                await AssertCounterFinalAsync($"round{round}/source.BytesSent", () => source.BytesSent);
                await AssertCounterFinalAsync($"round{round}/sink.BytesReceived", () => sink.BytesReceived);
            }
            finally
            {
                if (Interlocked.CompareExchange(ref shutdownStarted, 1, 0) == 0)
                {
                    // The scheduled shutdown never took over: this cleanup owns both
                    // endpoints and must release them under the deadline.
                    await DisposeWithDeadlineAsync(source, DisposeTimeout);
                    await DisposeWithDeadlineAsync(sink, DisposeTimeout);
                }
            }
        }
    }
}
