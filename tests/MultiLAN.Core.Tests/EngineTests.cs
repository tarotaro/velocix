using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Engine selection / retry / timeout / cancellation / statistics tests driven by a
/// scripted <see cref="INicBoundConnector"/> (deterministic failure injection). The
/// success path falls through to a real loopback connector, so established connections
/// are genuine sockets. Bindings use distinct names on the loopback address because
/// synthetic 192.168.x addresses cannot be bound on a test host.
/// </summary>
public class EngineTests : IDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _remote;

    public EngineTests()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(); // the kernel completes handshakes; these tests do not transfer data
        _remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
    }

    public void Dispose() => _listener.Stop();

    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);

    private static readonly NicBinding A = Nic("NIC-A");
    private static readonly NicBinding B = Nic("NIC-B");

    [Fact]
    public async Task Open_RoundRobin_AssignsAlternatingNics()
    {
        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        EngineConnection c1 = await engine.OpenAsync(_remote);
        EngineConnection c2 = await engine.OpenAsync(_remote);
        EngineConnection c3 = await engine.OpenAsync(_remote);

        // Each connection is pinned to its planned NIC, alternating in plan order.
        Assert.Equal(new[] { "NIC-A", "NIC-B", "NIC-A" }, connector.Calls.Select(c => c.NicName));
        Assert.Equal("NIC-A", c1.Binding.NicName);
        Assert.Equal("NIC-B", c2.Binding.NicName);
        Assert.Equal("NIC-A", c3.Binding.NicName);
        Assert.Equal("NIC-A", c1.Statistics.EstablishedNicName);

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(3, stats.TotalConnections);
        Assert.Equal(3, stats.Established);
    }

    [Fact]
    public async Task Open_LeastConnections_RebalancesToLeastLoadedNicAfterClose()
    {
        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.LeastConnections }, connector);

        // Opens: A (0v0 tie -> first), B (1v0 -> least), A (1v1 tie -> first). Active: A=2, B=1.
        EngineConnection c1 = await engine.OpenAsync(_remote);
        EngineConnection c2 = await engine.OpenAsync(_remote);
        EngineConnection c3 = await engine.OpenAsync(_remote);
        Assert.Equal(new[] { "NIC-A", "NIC-B", "NIC-A" }, connector.Calls.Select(c => c.NicName));

        c2.Close(); // B drops to 0 active while A stays at 2

        EngineConnection c4 = await engine.OpenAsync(_remote);
        Assert.Equal("NIC-B", c4.Binding.NicName); // least-loaded wins
        Assert.Equal(4, connector.Calls.Count);
    }

    [Fact]
    public async Task Open_Weighted_FollowsLinkSpeedProportions()
    {
        var connector = new ScriptedConnector();
        var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000 };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.WeightedByLinkSpeed }, connector, speeds);

        var connections = new List<EngineConnection>();
        for (int i = 0; i < 20; i++)
            connections.Add(await engine.OpenAsync(_remote));

        int a = connector.Calls.Count(c => c.NicName == "NIC-A");
        int b = connector.Calls.Count(c => c.NicName == "NIC-B");
        Assert.Equal(20, a + b);
        Assert.InRange(a, 15, 17); // 10G:2.5G -> 80% (exactly 16 of 20 for the planner interleave)
        Assert.Equal(20 - a, b);

        foreach (EngineConnection c in connections) c.Close();
    }

    [Fact]
    public async Task Open_FirstNicRefused_RetriesOnDifferentNic()
    {
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        EngineConnection conn = await engine.OpenAsync(_remote);

        Assert.Equal("NIC-B", conn.Binding.NicName);
        Assert.Equal(ConnectionStatus.Established, conn.Statistics.Status);
        Assert.Equal("NIC-B", conn.Statistics.EstablishedNicName);
        Assert.Equal(2, conn.Statistics.ConnectAttempts);
        Assert.Contains("SocketException", conn.Statistics.LastError);
        Assert.Equal(new[] { ("NIC-A", 1), ("NIC-B", 1) }, connector.Calls);

        conn.Close();
    }

    [Fact]
    public async Task Open_AllNicsRefused_FailsAfterMaxAttemptsAndThrows()
    {
        var connector = new ScriptedConnector
        {
            Script = (_, _, _) => ScriptedConnector.Refused(),
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin, MaxConnectAttempts = 3 }, connector);

        ConnectionOpenFailedException ex = await Assert.ThrowsAsync<ConnectionOpenFailedException>(
            async () => { await engine.OpenAsync(_remote); });

        Assert.Equal(ConnectionStatus.Failed, ex.Statistics.Status);
        Assert.Equal(3, ex.Statistics.ConnectAttempts);
        Assert.NotNull(ex.Statistics.FailureReason);
        Assert.Contains("SocketException", ex.Statistics.FailureReason);
        // attempt 1: NIC-A, attempt 2: NIC-B (untried preferred), attempt 3: cycles back
        Assert.Equal(new[] { "NIC-A", "NIC-B", "NIC-A" }, connector.Calls.Select(c => c.NicName));

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(1, stats.Failed);
        var failure = Assert.Single(stats.Failures);
        Assert.Equal(1, failure.ConnectionId);
    }

    [Fact]
    public async Task Open_TimeoutOnFirstNic_RetriesAndSucceeds()
    {
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A"
                ? ScriptedConnector.TimeOutAsync(TimeSpan.FromMilliseconds(150))
                : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        EngineConnection conn = await engine.OpenAsync(_remote);

        Assert.Equal("NIC-B", conn.Binding.NicName);
        Assert.Equal(2, conn.Statistics.ConnectAttempts);
        Assert.Contains("timed out", conn.Statistics.LastError);

        conn.Close();
    }

    [Fact]
    public async Task Open_AllTimeouts_FailsWithTimeoutReason()
    {
        var connector = new ScriptedConnector
        {
            Script = (_, _, _) => ScriptedConnector.TimeOutAsync(TimeSpan.FromMilliseconds(100)),
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin, MaxConnectAttempts = 2 }, connector);

        ConnectionOpenFailedException ex = await Assert.ThrowsAsync<ConnectionOpenFailedException>(
            async () => { await engine.OpenAsync(_remote); });

        Assert.Equal(ConnectionStatus.Failed, ex.Statistics.Status);
        Assert.Equal(2, ex.Statistics.ConnectAttempts);
        Assert.Contains("timed out", ex.Statistics.FailureReason);
    }

    [Fact]
    public async Task Open_PreCancelled_RecordsCancelledAndNeverTouchesConnector()
    {
        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B }, null, connector);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => { await engine.OpenAsync(_remote, cts.Token); });

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(1, stats.TotalConnections);
        Assert.Equal(1, stats.Cancelled);
        Assert.Equal("cancelled by caller", Assert.Single(stats.Failures).Reason);
        Assert.Empty(connector.Calls);
    }

    [Fact]
    public async Task Open_CancelledMidConnect_RecordsCancelledAndDoesNotRetry()
    {
        var connector = new ScriptedConnector
        {
            Script = (binding, _, ct) => binding.NicName == "NIC-A" ? ScriptedConnector.HangAsync(ct) : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin, MaxConnectAttempts = 2 }, connector);

        using var cts = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => { await engine.OpenAsync(_remote, cts.Token); });

        Assert.Single(connector.Calls); // NIC-A attempt hung, then cancelled; no retry after caller cancellation
        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(1, stats.Cancelled);
        Assert.Equal("cancelled by caller", Assert.Single(stats.Failures).Reason);
    }

    [Fact]
    public async Task OpenMany_PartialFailures_ReturnsSuccessesAndRecordsFailures()
    {
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin, MaxConnectAttempts = 1 }, connector);

        IReadOnlyList<EngineConnection> opened = await engine.OpenManyAsync(4, _remote);

        Assert.Equal(2, opened.Count); // plan A,B,A,B: NIC-A slots fail once (no retries), NIC-B slots succeed
        Assert.All(opened, c => Assert.Equal("NIC-B", c.Binding.NicName));

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(4, stats.TotalConnections);
        Assert.Equal(2, stats.Established);
        Assert.Equal(2, stats.Failed);
        Assert.Equal(2, stats.Failures.Count);

        foreach (EngineConnection c in opened) c.Close();
    }

    [Fact]
    public async Task OpenMany_CallerCancellation_ClosesAlreadyEstablishedConnections()
    {
        // NIC-A hangs until the caller cancels; NIC-B establishes immediately. When the
        // batch is cancelled, the connection established before the cancellation must be
        // closed by the engine instead of being leaked (review follow-up).
        //
        // Cancellation is triggered by a signal — once NIC-B's real connect has
        // established — not by a wall-clock timer (VELO-39): on a heavily loaded CI
        // runner the calling thread can stall long enough for a fixed-delay CTS to fire
        // before OpenManyAsync even creates its worker tasks. Task.Run only checks the
        // token when the task is created, so both tasks would be born cancelled, no
        // connect would ever be attempted or recorded, and the cleanup contract would go
        // untested (the observed CI failure: TotalConnections 0 instead of 2). The
        // signal-based trigger removes that race; every contract assertion is unchanged.
        using var established = new SemaphoreSlim(0, 1);
        var connector = new ScriptedConnector
        {
            Script = (binding, _, ct) => binding.NicName == "NIC-A" ? ScriptedConnector.HangAsync(ct) : null,
            OnRealConnectEstablished = _ => established.Release(),
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        using var cts = new CancellationTokenSource();
        // OpenManyAsync creates both worker tasks (with a live token) before its first
        // await, so by the time this returns neither task can be born cancelled.
        Task<IReadOnlyList<EngineConnection>> batch = engine.OpenManyAsync(2, _remote, cts.Token);

        // Wait generously for the NIC-B connect (loopback: milliseconds). A timeout means
        // the environment is broken, not that the contract failed; cancel either way so
        // the batch unwinds cleanly.
        bool establishedInTime = await established.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch);
        Assert.True(establishedInTime, "NIC-B did not establish within 30s — cannot test mid-batch cancellation.");

        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(2, stats.TotalConnections);
        Assert.Equal(0, stats.Established); // the established one was cleaned up, not leaked
        Assert.Equal(1, stats.Closed);      // cleanup closed it gracefully
        Assert.Equal(1, stats.Cancelled);   // the hung attempt was cancelled by the caller
        Assert.Equal(0, stats.Pending);
    }

    [Fact]
    public async Task OpenMany_PreCancelledToken_AttemptsNothingAndRecordsNoConnections()
    {
        // VELO-39 regression pin: when the caller's token is already cancelled at batch
        // start, every worker task is born cancelled (Task.Run checks the token only when
        // the task is created) — no connect is attempted and no connection is recorded.
        // This is the exact state the timer-driven cancellation test used to land in on
        // loaded CI runners (TotalConnections 0 instead of 2). The contract for this path
        // is: throw OperationCanceledException, touch nothing, leak nothing.
        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => { await engine.OpenManyAsync(2, _remote, cts.Token); });

        Assert.Empty(connector.Calls); // no connect was ever attempted
        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(0, stats.TotalConnections);
        Assert.Equal(0, stats.Pending);
        Assert.Equal(0, stats.Established);
        Assert.Equal(0, stats.Closed);
        Assert.Equal(0, stats.Cancelled);
    }

    [Fact]
    public async Task Snapshot_RollsUpAttemptsAndLatencyUnderEstablishedNic()
    {
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector);

        EngineConnection conn = await engine.OpenAsync(_remote); // NIC-A refused -> established on NIC-B
        conn.Close();

        EngineStatistics stats = engine.Snapshot();
        NicStatistics nicB = stats.PerNic.Single(n => n.NicName == "NIC-B");
        Assert.Equal(1, nicB.ConnectionsClosed);
        Assert.Equal(2, nicB.ConnectAttempts); // both attempts roll up under the carrying NIC
        Assert.NotNull(nicB.AverageConnectLatency);
        Assert.True(nicB.AverageConnectLatency!.Value >= TimeSpan.Zero);
        Assert.NotNull(stats.AverageConnectLatency);
    }

    [Fact]
    public async Task Snapshot_BoundsDetailsAndCountsOutOfOrderCompletionsOnce()
    {
        var firstAttempt = new TaskCompletionSource<NicBoundConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ScriptedConnector
        {
            Script = (binding, attempt, _) => binding == A && attempt == 1 ? firstAttempt.Task :
                binding == A ? ScriptedConnector.Refused() : Task.FromResult(new NicBoundConnection
                {
                    Binding = binding,
                    Socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp),
                    UnicastInterfaceApplied = false,
                }),
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 1, Strategy = LoadBalancingStrategy.RoundRobin }, connector);
        Task<EngineConnection> oldest = engine.OpenAsync(_remote);
        int count = ConnectionEngine.MaxRecentFailures + 12;
        for (int i = 0; i < count; i++)
        {
            (await engine.OpenAsync(_remote)).Close();
            await Assert.ThrowsAsync<ConnectionOpenFailedException>(() => engine.OpenAsync(_remote));
        }

        Assert.Equal(1, engine.ActiveStatisticsCount);
        Assert.Equal(1, engine.Snapshot().Pending);
        firstAttempt.SetException(new IOException("late failure"));
        await Assert.ThrowsAsync<ConnectionOpenFailedException>(() => oldest);
        Assert.Equal(0, engine.ActiveStatisticsCount);
        for (int i = 0; i < 2; i++)
        {
            EngineStatistics snapshot = engine.Snapshot();
            Assert.Equal(2 * count + 1, snapshot.TotalConnections);
            Assert.Equal(count + 1, snapshot.Failed);
            Assert.Equal(count, snapshot.Closed);
            Assert.Equal(count, snapshot.ConnectLatencySamples);
            Assert.Equal(count + 1, snapshot.PerNic.Single(n => n.NicName == A.NicName).ConnectAttempts);
            Assert.Equal(Enumerable.Range(count - ConnectionEngine.MaxRecentFailures + 1,
                ConnectionEngine.MaxRecentFailures).Select(n => 2 * n + 1),
                snapshot.Failures.Select(f => f.ConnectionId));
        }
    }

    // Hold a genuine successful socket result just before the engine accounts for it.
    private sealed class PausedSocketOperations : SocketOperations
    {
        public TaskCompletionSource Transferred { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> buffer, CancellationToken token)
            => await PauseAsync(await base.SendAsync(socket, buffer, token));

        internal override async ValueTask<int> ReceiveAsync(Socket socket, Memory<byte> buffer, CancellationToken token)
            => await PauseAsync(await base.ReceiveAsync(socket, buffer, token));

        private async Task<int> PauseAsync(int transferred)
        {
            Transferred.SetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return transferred;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebuild_CarriesSuccessfulTransferCompletingDuringDispose(bool send)
    {
        var io = new PausedSocketOperations();
        var connector = new ScriptedConnector
        {
            Script = async (binding, _, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(_remote, token);
                return new NicBoundConnection { Binding = binding, Socket = socket, Operations = io, UnicastInterfaceApplied = false };
            },
        };
        await using var engine = new ConnectionEngine(new[] { A }, connector: connector);
        EngineConnection connection = await engine.OpenAsync(_remote);
        using Socket peer = await _listener.AcceptSocketAsync();
        byte[] data = { 42 };
        if (!send) Assert.Equal(1, await peer.SendAsync(data));
        Task<int> operation = send ? connection.SendAsync(data) : connection.ReceiveAsync(data);
        await io.Transferred.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var history = new EngineStatisticsAccumulator();
        async Task CaptureAsync()
        {
            await engine.DisposeAsync();
            history.Capture(engine.Snapshot());
        }

        Task capture = CaptureAsync();
        try
        {
            Assert.True(connection.IsClosed);
            Assert.False(capture.IsCompleted);
        }
        finally { io.Resume.SetResult(); }

        Assert.Equal(1, await operation);
        await capture;
        await using var next = new ConnectionEngine(new[] { B });
        EngineStatistics merged = history.Merge(next.Snapshot());
        NicStatistics row = Assert.Single(merged.PerNic);
        Assert.Equal(A.NicName, row.NicName);
        Assert.Equal(1, merged.Closed);
        Assert.Equal(send ? 1 : 0, merged.TotalBytesSent);
        Assert.Equal(send ? 0 : 1, merged.TotalBytesReceived);
        Assert.Equal(merged.TotalBytesSent, row.BytesSent);
        Assert.Equal(merged.TotalBytesReceived, row.BytesReceived);
    }

    [Fact]
    public async Task Dispose_DuringPendingConnect_CannotPublishALateSocket()
    {
        var connected = new TaskCompletionSource<NicBoundConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ScriptedConnector { Script = (_, _, _) => connected.Task };
        await using var engine = new ConnectionEngine(new[] { A }, connector: connector);
        Task<EngineConnection> opening = engine.OpenAsync(_remote);
        await engine.DisposeAsync();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        connected.SetResult(new NicBoundConnection { Socket = socket, Binding = A, UnicastInterfaceApplied = false });
        await Assert.ThrowsAsync<ObjectDisposedException>(() => opening);
        Assert.True(socket.SafeHandle.IsClosed);
        Assert.Equal(0, engine.ActiveStatisticsCount);
        Assert.Equal(1, engine.Snapshot().Cancelled);
    }

    [Fact]
    public async Task Dispose_ClosesOpenConnectionsAndRejectsNewOpens()
    {
        var connector = new ScriptedConnector();
        var engine = new ConnectionEngine(new[] { A, B }, null, connector);

        EngineConnection c1 = await engine.OpenAsync(_remote);
        EngineConnection c2 = await engine.OpenAsync(_remote);
        await engine.DisposeAsync();

        Assert.True(c1.IsClosed);
        Assert.True(c2.IsClosed);
        EngineStatistics stats = engine.Snapshot();
        Assert.Equal(2, stats.Closed);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => { await engine.OpenAsync(_remote); });
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        Assert.Throws<ArgumentException>(() => new ConnectionEngine(Array.Empty<NicBinding>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionEngine(new[] { A },
            new EngineOptions { MaxConnectAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionEngine(new[] { A },
            new EngineOptions { ConnectTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionEngine(new[] { A },
            new EngineOptions { OperationTimeout = TimeSpan.Zero }));
    }
}

/// <summary>
/// Test double for <see cref="INicBoundConnector"/>: records every attempt and can
/// inject scripted failures/timeouts per NIC; unscripted calls fall through to a real
/// loopback connector so successful opens produce genuine sockets.
/// </summary>
internal sealed class ScriptedConnector : INicBoundConnector
{
    private readonly INicBoundConnector _fallback = new NicBoundConnector(applyUnicastInterface: false);
    private readonly ConcurrentDictionary<string, int> _attemptsByNic = new();
    private readonly List<(string NicName, int Attempt)> _calls = new();
    private readonly object _lock = new();

    /// <summary>
    /// Per-NIC script keyed by (binding, attempt number for that NIC, caller token).
    /// Returning null delegates to the real connector; returning a faulted/delayed
    /// task injects the failure or timeout.
    /// </summary>
    public Func<NicBinding, int, CancellationToken, Task<NicBoundConnection>?>? Script { get; set; }

    /// <summary>
    /// Invoked (on the connecting thread) after a non-scripted connect — the real
    /// loopback fallback — succeeds, with the binding it connected on. Lets tests
    /// synchronise on a genuinely established connection instead of racing a
    /// wall-clock cancellation window (VELO-39).
    /// </summary>
    public Action<NicBinding>? OnRealConnectEstablished { get; set; }

    public async Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        int attempt = _attemptsByNic.AddOrUpdate(binding.NicName, 1, (_, n) => n + 1);
        lock (_lock) _calls.Add((binding.NicName, attempt));

        if (Script is not null)
        {
            Task<NicBoundConnection>? scripted = Script(binding, attempt, cancellationToken);
            if (scripted is not null) return await scripted.ConfigureAwait(false);
        }
        NicBoundConnection established =
            await _fallback.ConnectAsync(binding, remote, timeout, cancellationToken).ConfigureAwait(false);
        OnRealConnectEstablished?.Invoke(binding);
        return established;
    }

    public IReadOnlyList<(string NicName, int Attempt)> Calls
    {
        get { lock (_lock) return _calls.ToList(); }
    }

    public static Task<NicBoundConnection> Refused() =>
        Task.FromException<NicBoundConnection>(new SocketException((int)SocketError.ConnectionRefused));

    /// <summary>Simulates a connect timeout: cancels itself after the given delay, like the real connector does.</summary>
    public static async Task<NicBoundConnection> TimeOutAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(delay);
        await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token).ConfigureAwait(false);
        throw new InvalidOperationException("unreachable: the delay should have been cancelled");
    }

    /// <summary>Delays until the caller cancels (simulates a slow/hanging connect).</summary>
    public static async Task<NicBoundConnection> HangAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("unreachable: the delay should have been cancelled");
    }
}
