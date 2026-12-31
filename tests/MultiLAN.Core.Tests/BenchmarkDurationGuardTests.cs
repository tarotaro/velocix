using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// VELO-290: <see cref="MultiNicBenchmark"/> must reject durations the .NET deadline
/// timer cannot represent — above <see cref="BenchmarkOptions.MaxDurationSeconds"/> or
/// negative — before ANY preparation work (planning, DNS resolution, payload allocation,
/// connection attempts). Without the guard the ArgumentOutOfRangeException from the
/// CancellationTokenSource(TimeSpan, ...) construction surfaces only after all of that
/// has run. The guard throws synchronously, before the first await, so the returned
/// task is already faulted when the call returns; the boundary values (0 and the
/// maximum) pass the guard and the run then completes as a normal result. Every test
/// here is stub-driven: no real time elapses and no network traffic is attempted.
///
/// The ordering proof is two-sided. The host is an IP literal, so DNS resolution
/// completes synchronously even if the guard were moved later — the already-faulted
/// assertion alone would not catch that. The invalid-value tests therefore also hand
/// the benchmark a read-tracking LinkSpeeds dictionary, which ConnectionPlanner's
/// constructor consumes eagerly, and assert zero reads: planning provably never ran.
/// The boundary tests assert the same dictionary IS read, so the tracker cannot pass
/// the invalid-value tests vacuously.
/// </summary>
public class BenchmarkDurationGuardTests
{
    private static NicBinding LoopbackNic() => new("loopback", IPAddress.Loopback, 0);

    private static BenchmarkOptions Options(int durationSeconds,
        IReadOnlyDictionary<NicBinding, long>? linkSpeeds = null) => new()
    {
        Host = "127.0.0.1",
        Port = 5201,
        ConnectionCount = 1,
        DurationSeconds = durationSeconds,
        LinkSpeeds = linkSpeeds,
    };

    [Theory]
    [InlineData(4_294_968)] // one second above the timer ceiling: 4294968000 ms > uint.MaxValue
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task OutOfRangeDuration_FaultsBeforeAnyPreparation(int duration)
    {
        var connector = new RecordingConnector();
        var benchmark = new MultiNicBenchmark(connector);
        // ConnectionPlanner's constructor reads LinkSpeeds eagerly, so zero reads pin
        // the ordering: planning provably never ran. The already-faulted assertion
        // alone would not catch a guard moved after planning — the host is an IP
        // literal, so ResolveAsync completes synchronously either way.
        var speeds = new RecordingLinkSpeeds();

        Task run = benchmark.RunAsync([LoopbackNic()], Options(duration, speeds));

        // The guard sits before the first await, so the task is ALREADY faulted when
        // RunAsync returns. A pending task here would mean planning / resolution ran.
        Assert.True(run.IsCompleted);

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run);
        Assert.Equal("DurationSeconds", ex.ParamName);
        Assert.Empty(connector.Attempts); // no connection was ever attempted
        Assert.Equal(0, speeds.Reads);    // and the planner never consumed the link speeds
    }

    [Fact]
    public async Task OutOfRangeDuration_Bidirectional_FaultsBeforeAnyPreparation()
    {
        var connector = new RecordingConnector();
        var benchmark = new MultiNicBenchmark(connector);
        var speeds = new RecordingLinkSpeeds(); // see the theory above: zero reads = no planning

        // The second public entry point shares the guard via RunDirectionsAsync.
        Task<IReadOnlyList<BenchmarkResult>> run =
            benchmark.RunBidirectionalAsync([LoopbackNic()], Options(4_294_968, speeds), 5202);

        Assert.True(run.IsCompleted);
        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => run);
        Assert.Equal("DurationSeconds", ex.ParamName);
        Assert.Empty(connector.Attempts);
        Assert.Equal(0, speeds.Reads);
    }

    [Theory]
    [InlineData(0)] // TimeSpan.Zero is settable; the CLI still rejects 0 on its side
    [InlineData(BenchmarkOptions.MaxDurationSeconds)] // the exact timer ceiling: 4294967000 ms
    public async Task BoundaryDuration_PassesGuardAndRunCompletes(int duration)
    {
        var connector = new RecordingConnector();
        var benchmark = new MultiNicBenchmark(connector);
        var speeds = new RecordingLinkSpeeds();

        // The scripted connector fails every connection at once, so the run completes
        // in milliseconds even at the maximum duration — the deadline is a cap, never
        // a wait, and no real time elapses here.
        BenchmarkResult result = await benchmark.RunAsync([LoopbackNic()], Options(duration, speeds));

        Assert.NotEmpty(connector.Attempts); // the guard let the value through to connecting
        // Positive control for the invalid-value tests: planning really does read the
        // dictionary, so their zero-read assertion is not vacuously true.
        Assert.True(speeds.Reads > 0, "ConnectionPlanner should have read the link speeds.");
        var nic = Assert.Single(result.PerNic);
        Assert.Equal(1, nic.ConnectionsFailed);
        Assert.NotEmpty(nic.Errors);
    }

    /// <summary>Records every connection attempt and fails it: proves the guard rejects
    /// out-of-range durations before connecting, and that boundary durations reach the
    /// connection phase (after which the run completes as a normal failed result).</summary>
    private sealed class RecordingConnector : INicBoundConnector
    {
        public ConcurrentBag<(NicBinding Binding, IPEndPoint Remote)> Attempts { get; } = new();

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Attempts.Add((binding, remote));
            throw new IOException("Scripted failure: the guard tests never reach a listener.");
        }
    }

    /// <summary>LinkSpeeds fake that counts every read. ConnectionPlanner's constructor
    /// pulls each binding's speed eagerly (via GetValueOrDefault -> TryGetValue), so any
    /// read means planning ran; zero reads prove the duration guard rejected the options
    /// before the planner was ever constructed. Empty on purpose — the guard tests never
    /// get far enough to use the values, and a missing key simply means weight one.</summary>
    private sealed class RecordingLinkSpeeds : IReadOnlyDictionary<NicBinding, long>
    {
        private readonly Dictionary<NicBinding, long> _speeds = new();

        public int Reads { get; private set; }

        public long this[NicBinding key] { get { Reads++; return _speeds[key]; } }

        public IEnumerable<NicBinding> Keys { get { Reads++; return _speeds.Keys; } }

        public IEnumerable<long> Values { get { Reads++; return _speeds.Values; } }

        public int Count => _speeds.Count;

        public bool ContainsKey(NicBinding key) { Reads++; return _speeds.ContainsKey(key); }

        public bool TryGetValue(NicBinding key, out long value)
        {
            Reads++;
            return _speeds.TryGetValue(key, out value);
        }

        public IEnumerator<KeyValuePair<NicBinding, long>> GetEnumerator()
        {
            Reads++;
            return _speeds.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}