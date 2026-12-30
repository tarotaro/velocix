using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Net;
using MultiLAN.Service.Engine;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Statistics-across-rebuilds tests for <see cref="EngineSession"/> (VELO-60,
/// docs/adr/0015): real loopback engines, real sockets, real byte accounting — the
/// session disposes an engine on every <see cref="EngineSession.Rebuild"/> and the
/// cumulative statistics must survive that dispose exactly once (no double counting),
/// while the live gauges honestly describe the current engine only.
/// </summary>
public class EngineSessionStatisticsTests : IAsyncLifetime
{
    private TcpSink _sink = null!;
    private EngineSession _session = null!;

    public async Task InitializeAsync()
    {
        _sink = new TcpSink(IPAddress.Loopback, 0);
        _sink.Start();
        _session = new EngineSession(null, NullLogger<EngineSession>.Instance);
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _session.DisposeAsync();
        await _sink.DisposeAsync();
    }

    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);

    private static IReadOnlyDictionary<string, long> NoSpeeds(params string[] names)
    {
        var speeds = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string name in names) speeds[name] = 2_500_000_000;
        return speeds;
    }

    /// <summary>Opens one real loopback connection through the session's engine and transfers payload bytes.</summary>
    private async Task<long> TransferThroughSessionAsync(int bytes)
    {
        (ConnectionEngine? engine, _) = _session.Current;
        Assert.NotNull(engine);

        await using EngineConnection connection = await engine!.OpenAsync(
            new IPEndPoint(IPAddress.Loopback, _sink.Port));
        byte[] payload = new byte[bytes];
        Random.Shared.NextBytes(payload);
        int sent = await connection.SendAsync(payload);
        Assert.Equal(bytes, sent);

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (_sink.BytesReceived < bytes && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(bytes, _sink.BytesReceived);

        connection.Close();
        return bytes;
    }

    [Fact]
    public async Task Snapshot_BeforeAnyRebuild_IsTheEnginesOwnSnapshot()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(64 * 1024);

        EngineStatistics stats = _session.Snapshot();

        // No engine was disposed yet: the snapshot is the engine's own accounting, unchanged.
        Assert.Equal(1, stats.TotalConnections);
        Assert.Equal(64 * 1024, stats.TotalBytesSent);
        Assert.Equal(1, stats.Closed);
    }

    [Fact]
    public async Task Rebuild_PreservesCumulativeStatistics_AndResetsLiveGauges()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(64 * 1024);

        // Rebuild with an extra NIC: the old engine (and its recorded connection) is disposed.
        _session.Rebuild(new[] { Nic("NIC-A"), Nic("NIC-B") }, NoSpeeds("NIC-A", "NIC-B"));

        EngineStatistics stats = _session.Snapshot();
        Assert.Equal(1, stats.TotalConnections);      // generation 1's connection, carried
        Assert.Equal(64 * 1024, stats.TotalBytesSent); // ...and its bytes
        Assert.Equal(1, stats.Closed);
        Assert.Equal(0, stats.Established);            // live gauge: the new engine is idle
        Assert.Equal(0, stats.Pending);

        NicStatistics row = Assert.Single(stats.PerNic);
        Assert.Equal("NIC-A", row.NicName);
        Assert.Equal(64 * 1024, row.BytesSent);
        Assert.Equal(1, row.ConnectionsClosed);

        // A live connection on the new generation shows up in the gauge next to the
        // carried history (the gauge never mixes generations).
        (ConnectionEngine? engine, _) = _session.Current;
        await using EngineConnection live = await engine!.OpenAsync(
            new IPEndPoint(IPAddress.Loopback, _sink.Port));
        EngineStatistics mid = _session.Snapshot();
        Assert.Equal(1, mid.Established);              // live gauge: current engine only
        Assert.Equal(64 * 1024, mid.TotalBytesSent);   // carried bytes still reported

        await live.SendAsync(new byte[32 * 1024]);
        live.Close();

        // New activity adds to the carried totals (never replaces them).
        stats = _session.Snapshot();
        Assert.Equal(2, stats.TotalConnections);
        Assert.Equal(96 * 1024, stats.TotalBytesSent);
        Assert.Equal(0, stats.Established);
        Assert.Equal(2, stats.Closed);
    }

    private sealed class ScriptedRtt : ITcpRttSampler
    {
        public Func<Socket, TimeSpan?> Sample { get; set; } = _ => TimeSpan.FromMilliseconds(10);
        public TimeSpan? TrySample(Socket socket) => Sample(socket);
    }

    [Fact]
    public async Task Rebuild_WaitsForCancelledReceiveAndFinalRttBeforeCapturing()
    {
        var sampler = new ScriptedRtt();
        await using var session = new EngineSession(null, NullLogger<EngineSession>.Instance,
            (bindings, _, options) => new ConnectionEngine(bindings, options, rttSampler: sampler));
        session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        ConnectionEngine engine = session.Current.Engine!;
        var remote = new IPEndPoint(IPAddress.Loopback, _sink.Port);
        EngineConnection first = await engine.OpenAsync(remote);
        await engine.OpenAsync(remote);

        using var release = new ManualResetEventSlim();
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuilding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sampler.Sample = _ =>
        {
            if (cancelling.TrySetResult())
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return TimeSpan.FromMilliseconds(40);
            }
            rebuilding.TrySetResult(); // Rebuild is closing the second connection.
            return null;
        };

        using var cancelled = new CancellationTokenSource();
        Task<int> read = first.ReceiveAsync(new byte[1], cancelled.Token);
        Task cancel = Task.Run(cancelled.Cancel);
        await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task rebuild = Task.Run(() => session.Rebuild(new[] { Nic("NIC-B") }, NoSpeeds("NIC-B")));
        try
        {
            await rebuilding.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(first.DisposeAsync().IsCompleted);
            Assert.False(rebuild.IsCompleted);
        }
        finally { release.Set(); }
        await Task.WhenAll(cancel, rebuild);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        EngineStatistics merged = session.Snapshot();
        Assert.Equal(2, merged.TotalConnections);
        Assert.Equal(1, merged.Closed);
        Assert.Equal(1, merged.Cancelled);
        Assert.Equal("receive cancelled", Assert.Single(merged.Failures).Reason);
        Assert.Equal(2, merged.TcpRttSamples);
        Assert.Equal(TimeSpan.FromMilliseconds(25), merged.AverageTcpRtt);
        Assert.Equal(merged.AverageTcpRtt, Assert.Single(merged.PerNic).AverageTcpRtt);
    }

    [Fact]
    public async Task Rebuild_CarriesHistoryForANicRemovedFromTheBindingSet()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(16 * 1024);

        // NIC-A is removed from the machine: the engine is rebuilt without it.
        _session.Rebuild(new[] { Nic("NIC-B") }, NoSpeeds("NIC-B"));

        EngineStatistics stats = _session.Snapshot();
        NicStatistics removed = Assert.Single(stats.PerNic, r => r.NicName == "NIC-A");
        Assert.Equal(16 * 1024, removed.BytesSent); // historical bytes of the removed NIC
        Assert.Equal(1, removed.ConnectionsClosed);
        Assert.Equal(0, removed.ConnectionsEstablished); // no live connections on a removed NIC
        Assert.Equal(16 * 1024, stats.TotalBytesSent);
    }

    [Fact]
    public async Task MultipleRebuilds_EveryGenerationCountedExactlyOnce()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(10 * 1024); // gen1: one connection on NIC-A
        long sinkAfterGen1 = _sink.BytesReceived; // the sink is shared and cumulative

        _session.Rebuild(new[] { Nic("NIC-A"), Nic("NIC-B") }, NoSpeeds("NIC-A", "NIC-B"));

        // gen2: two concurrent connections — LeastConnections spreads them across the
        // two NICs (the first sees zero active on both and takes NIC-A, the second
        // sees NIC-A busy and takes NIC-B).
        (ConnectionEngine? engine, _) = _session.Current;
        await using EngineConnection c1 = await engine!.OpenAsync(
            new IPEndPoint(IPAddress.Loopback, _sink.Port));
        await using EngineConnection c2 = await engine.OpenAsync(
            new IPEndPoint(IPAddress.Loopback, _sink.Port));
        Assert.Equal("NIC-A", c1.Binding.NicName);
        Assert.Equal("NIC-B", c2.Binding.NicName);
        await c1.SendAsync(new byte[10 * 1024]);
        await c2.SendAsync(new byte[10 * 1024]);

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (_sink.BytesReceived < sinkAfterGen1 + 20 * 1024 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(sinkAfterGen1 + 20 * 1024, _sink.BytesReceived); // gen2 added exactly 20 KB
        c1.Close();
        c2.Close();

        _session.Rebuild(new[] { Nic("NIC-B") }, NoSpeeds("NIC-B")); // gen3: disposes gen2
        _session.Rebuild(new[] { Nic("NIC-B") }, NoSpeeds("NIC-B")); // gen4: no traffic

        EngineStatistics stats = _session.Snapshot();
        Assert.Equal(3, stats.TotalConnections);            // 1 (gen1) + 2 (gen2), each once
        Assert.Equal(30 * 1024, stats.TotalBytesSent);      // 10 + 10 + 10, no double counting
        Assert.Equal(3, stats.Closed);
        Assert.Equal(0, stats.Established);

        // Both NICs keep their own history rows across all generations.
        Assert.Equal(20 * 1024, Assert.Single(stats.PerNic, r => r.NicName == "NIC-A").BytesSent);
        Assert.Equal(10 * 1024, Assert.Single(stats.PerNic, r => r.NicName == "NIC-B").BytesSent);
    }

    [Fact]
    public async Task Rebuild_CarriesFailureDetails_WithUniqueSessionWideIds()
    {
        // Keep the port reserved across both rebuilds. Without Listen, connections are refused.
        using var reservedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true,
        };
        reservedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var refusedEndpoint = (IPEndPoint)reservedSocket.LocalEndPoint!;

        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await Assert.ThrowsAsync<ConnectionOpenFailedException>(() =>
            _session.Current.Engine!.OpenAsync(refusedEndpoint));

        EngineStatistics first = _session.Snapshot();
        Assert.Equal(1, first.Failed);
        ConnectionFailureInfo firstFailure = Assert.Single(first.Failures);

        // Second generation fails too: its engine-local id (1) must not collide with the
        // carried failure's id — the merged report keeps every id unique.
        _session.Rebuild(new[] { Nic("NIC-B") }, NoSpeeds("NIC-B"));
        await Assert.ThrowsAsync<ConnectionOpenFailedException>(() =>
            _session.Current.Engine!.OpenAsync(refusedEndpoint));

        EngineStatistics merged = _session.Snapshot();
        Assert.Equal(2, merged.Failed);
        Assert.Equal(2, merged.TotalConnections);
        Assert.Equal(2, merged.Failures.Count);
        int[] ids = merged.Failures.Select(f => f.ConnectionId).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Contains(firstFailure.Reason, merged.Failures[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionDispose_CapturesTheCurrentGenerationToo()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(8 * 1024);

        await _session.DisposeAsync(); // disposes (and captures) the current generation

        EngineStatistics stats = _session.Snapshot();
        Assert.Equal(1, stats.TotalConnections);
        Assert.Equal(8 * 1024, stats.TotalBytesSent);
        Assert.Equal(0, stats.Established); // the disposed engine's connections are closed
    }

    [Fact]
    public async Task EmptyBindingSet_KeepsReportedHistory_HonestNoEngineState()
    {
        _session.Rebuild(new[] { Nic("NIC-A") }, NoSpeeds("NIC-A"));
        await TransferThroughSessionAsync(4 * 1024);

        // All NICs gone: the session has no engine, but the carried history is still true.
        _session.Rebuild(Array.Empty<NicBinding>(), new Dictionary<string, long>(StringComparer.Ordinal));

        EngineStatistics stats = _session.Snapshot();
        Assert.Equal(4 * 1024, stats.TotalBytesSent);
        Assert.Equal(1, stats.TotalConnections);
        Assert.Equal(0, stats.Established);
        Assert.Equal(0, stats.Pending);
        Assert.NotNull(_session.Detail); // ...and the session honestly reports "no engine"
    }
}
