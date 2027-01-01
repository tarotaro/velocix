using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;

namespace MultiLAN.Cli.Tests;

/// <summary>
/// Ends a benchmark run once the real sockets have done what the test needs: every planned
/// connection is established and has moved bytes, and every direction has a native RTT sample.
/// It only watches the real connector, transfers and sampler; it replaces none of them. If the
/// condition is never met the deadline never fires, and the caller's wall-clock limit ends the run.
/// </summary>
internal sealed class DeadlineAfterRtt(INicBoundConnector connector, int connections, int directions, TimeSpan duration)
    : INicBoundConnector, ISocketTransfer
{
    private readonly SocketTransfer _io = new();
    private readonly TcpInfoRttSampler _rtt = new();
    private readonly ConcurrentDictionary<Socket, (int Id, int Port)> _sockets = new();
    private readonly HashSet<int> _transferred = [];
    private readonly HashSet<int> _portsWithRtt = [];
    private readonly ConcurrentQueue<string> _stages = new();
    private readonly long _start = Stopwatch.GetTimestamp();
    private int _nextId;
    private bool _fired;

    public FakeTimeProvider Clock { get; } = new();
    public IEnumerable<string> Stages => _stages;

    /// <summary>Whether the condition was met. A run can also end early, e.g. when the source closes.</summary>
    public bool Fired { get { lock (_transferred) return _fired; } }

    /// <summary>How far the run got; "started" below "planned" means connection tasks never ran.</summary>
    public string Progress
    {
        get
        {
            lock (_transferred)
                return $"connections planned={connections} started={Volatile.Read(ref _nextId)} connected={_sockets.Count} transferred={_transferred.Count}; directions with RTT={_portsWithRtt.Count}/{directions}";
        }
    }

    public void Log(string stage) => _stages.Enqueue(FormattableString.Invariant(
        $"{Stopwatch.GetElapsedTime(_start).TotalMilliseconds,8:F1} ms  {stage} [pool threads={ThreadPool.ThreadCount}, pending={ThreadPool.PendingWorkItemCount}]"));

    public async Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        int id = Interlocked.Increment(ref _nextId);
        Log($"#{id} port {remote.Port}: connecting (deadline passed: {cancellationToken.IsCancellationRequested})");
        try
        {
            var connection = await connector.ConnectAsync(binding, remote, timeout, cancellationToken).ConfigureAwait(false);
            _sockets[connection.Socket] = (id, remote.Port);
            Log($"#{id} port {remote.Port}: connected from {connection.LocalEndPoint}");
            return connection;
        }
        catch (Exception ex)
        {
            Log($"#{id} port {remote.Port}: connect ended with {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    public async ValueTask<int> SendAsync(Socket socket, byte[] payload, CancellationToken cancellationToken)
        => Observe(socket, await _io.SendAsync(socket, payload, cancellationToken).ConfigureAwait(false));

    public async ValueTask<int> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
        => Observe(socket, await _io.ReceiveAsync(socket, buffer, cancellationToken).ConfigureAwait(false));

    private int Observe(Socket socket, int bytes)
    {
        if (bytes <= 0) return bytes;
        var (id, port) = _sockets[socket];
        bool fire;
        lock (_transferred)
        {
            if (_fired) return bytes;
            if (_transferred.Add(id)) Log($"#{id} port {port}: first transfer, {bytes} bytes");
            if (!_portsWithRtt.Contains(port) && _rtt.TrySample(socket) is { } rtt && rtt > TimeSpan.Zero)
            {
                _portsWithRtt.Add(port);
                Log(FormattableString.Invariant($"#{id} port {port}: RTT sample {rtt.TotalMilliseconds} ms"));
            }
            fire = _fired = _transferred.Count == connections && _portsWithRtt.Count == directions;
        }
        if (fire)
        {
            Log("firing the deadline");
            // Fired here, not from the test method: its continuation would need a free pool thread.
            Clock.Advance(duration);
        }
        return bytes;
    }
}
