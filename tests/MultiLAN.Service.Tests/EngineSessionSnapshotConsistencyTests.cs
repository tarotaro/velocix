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
/// A NIC change landing in the middle of <see cref="EngineSession.Snapshot"/> must not count
/// the replaced engine twice: once live, once as history (VELO-100).
///
/// The first engine's RTT sampler starts a rebuild while the session is taking its
/// snapshot, before it reads the byte counters and merges the carried history.
/// </summary>
public class EngineSessionSnapshotConsistencyTests
{
    private const int Payload = 64 * 1024;

    /// <summary>
    /// How long the snapshot is held open for the competing rebuild, counted from the moment
    /// the rebuild's thread is running. A consistent session makes the rebuild wait, so this
    /// always elapses; an inconsistent one lets it finish in milliseconds. A slow machine can
    /// therefore never cause a false failure.
    /// </summary>
    private static readonly TimeSpan RebuildWindow = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Each row is the sequence of binding sets applied while the snapshot is being taken.</summary>
    public static TheoryData<string, string[]> NicChanges => new()
    {
        { "added", new[] { "NIC-A,NIC-B" } },
        { "removed", new[] { "NIC-B" } },
        { "all removed", new[] { "" } },
        { "reconnected", new[] { "", "NIC-A" } },
    };

    [Theory]
    [MemberData(nameof(NicChanges))]
    public async Task NicChangeDuringSnapshot_CountsEveryByteOnce(string change, string[] bindingSets)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        var sampler = new CallbackRttSampler();
        await using var session = new EngineSession(
            null,
            NullLogger<EngineSession>.Instance,
            (bindings, speeds, options) =>
                new ConnectionEngine(bindings, options, linkSpeeds: speeds, rttSampler: sampler));

        Apply(session, "NIC-A");
        EngineConnection connection = await session.Current.Engine!.OpenAsync(
            new IPEndPoint(IPAddress.Loopback, sink.Port));
        Assert.Equal(Payload, await connection.SendAsync(new byte[Payload]));
        AssertCountedOnce(session.Snapshot(), expectedClosed: 0);

        Task? nicChange = null;
        bool finishedDuringSnapshot = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sampler.OnNextSample(() =>
        {
            nicChange = Task.Factory.StartNew(
                () =>
                {
                    started.SetResult();
                    foreach (string set in bindingSets) Apply(session, set);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Without this, a thread that starts late would miss the snapshot and the test
            // would pass without having tested anything.
            Assert.True(started.Task.Wait(Timeout), $"the '{change}' NIC change did not start during the snapshot");
            finishedDuringSnapshot = nicChange.Wait(RebuildWindow);
        });

        EngineStatistics during = session.Snapshot();

        Assert.True(nicChange is not null, $"the '{change}' NIC change did not run during the snapshot");
        await nicChange.WaitAsync(Timeout); // the rebuild was delayed, not lost or deadlocked
        Assert.Equal(1 + bindingSets.Count(set => set.Length > 0), session.CreatedEngineCount);

        // Equal readings on both sides of the change: no spike, and no drop after it.
        AssertCountedOnce(during, expectedClosed: 0);
        AssertCountedOnce(session.Snapshot(), expectedClosed: 1);
        Assert.False(finishedDuringSnapshot, $"the '{change}' NIC change completed inside a snapshot");
    }

    private static void AssertCountedOnce(EngineStatistics stats, int expectedClosed)
    {
        Assert.Equal(Payload, stats.TotalBytesSent);
        Assert.Equal(1, stats.TotalConnections);
        Assert.Equal(expectedClosed, stats.Closed);
        Assert.Equal(1 - expectedClosed, stats.Established);
        NicStatistics nic = Assert.Single(stats.PerNic);
        Assert.Equal("NIC-A", nic.NicName);
        Assert.Equal(Payload, nic.BytesSent);
        Assert.Equal(1, nic.ConnectAttempts);
    }

    private static void Apply(EngineSession session, string nicNames)
    {
        string[] names = nicNames.Split(',', StringSplitOptions.RemoveEmptyEntries);
        session.Rebuild(
            names.Select(name => new NicBinding(name, IPAddress.Loopback, 0)).ToList(),
            names.ToDictionary(name => name, _ => 2_500_000_000L, StringComparer.Ordinal));
    }

    private sealed class CallbackRttSampler : ITcpRttSampler
    {
        private Action? _callback;

        public void OnNextSample(Action callback) => Volatile.Write(ref _callback, callback);

        public TimeSpan? TrySample(Socket socket)
        {
            Interlocked.Exchange(ref _callback, null)?.Invoke();
            return null;
        }
    }
}
