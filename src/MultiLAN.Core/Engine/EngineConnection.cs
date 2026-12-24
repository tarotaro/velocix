using System.Net.Sockets;
using MultiLAN.Core.Net;

namespace MultiLAN.Core.Engine;

/// <summary>
/// A single NIC-pinned TCP connection opened by <see cref="ConnectionEngine"/>, with
/// cancellable send/receive and live <see cref="Statistics"/>.
///
/// The connection stays pinned to the NIC it was established on for its whole lifetime
/// (no mid-stream migration — docs/adr/0003). A cancelled or timed-out operation
/// terminates the connection, because socket state after a cancelled overlapped
/// operation is not reliable.
/// </summary>
public sealed class EngineConnection : IAsyncDisposable
{
    private readonly NicBoundConnection _connection;
    private readonly EngineOptions _options;
    private readonly Action<EngineConnection> _onClosed;
    private readonly ITcpRttSampler _rttSampler;
    private int _finalized; // 0 = open, 1 = finalized (Interlocked)

    internal EngineConnection(
        NicBoundConnection connection,
        ConnectionStatistics statistics,
        EngineOptions options,
        Action<EngineConnection> onClosed,
        ITcpRttSampler rttSampler)
    {
        _connection = connection;
        _options = options;
        _onClosed = onClosed;
        _rttSampler = rttSampler;
        Statistics = statistics;
        Binding = connection.Binding;
        RefreshTcpRtt();
    }

    /// <summary>The NIC binding this connection is pinned to (after connect retries).</summary>
    public NicBinding Binding { get; }

    /// <summary>Live statistics for this connection.</summary>
    public ConnectionStatistics Statistics { get; }

    /// <summary>True once the connection has been closed, failed or cancelled.</summary>
    public bool IsClosed => Volatile.Read(ref _finalized) != 0;

    /// <summary>
    /// Sends <paramref name="buffer"/> and returns the number of bytes the socket
    /// accepted. Honours <see cref="EngineOptions.OperationTimeout"/> when set.
    /// Cancellation aborts the operation and terminates the connection.
    /// </summary>
    public async Task<int> SendAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.OperationTimeout is { } timeout && timeout > TimeSpan.Zero)
            cts.CancelAfter(timeout);

        int sent;
        try
        {
            sent = await _connection.Socket.SendAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Finalize(ConnectionStatus.Cancelled, "send cancelled");
                throw;
            }
            Finalize(ConnectionStatus.Failed, $"send timed out after {timeoutLabel()}");
            throw new TimeoutException($"send timed out after {timeoutLabel()}.", oce);
        }
        catch (ObjectDisposedException)
        {
            throw; // closed underneath us; stats already finalized by the closer
        }
        catch (Exception ex)
        {
            Finalize(ConnectionStatus.Failed, $"send failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        Interlocked.Add(ref Statistics._bytesSent, sent);
        return sent;
    }

    /// <summary>
    /// Receives into <paramref name="buffer"/> and returns the number of bytes read
    /// (0 = peer shut down its side). Honours <see cref="EngineOptions.OperationTimeout"/>
    /// when set. Cancellation aborts the operation and terminates the connection.
    /// </summary>
    public async Task<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.OperationTimeout is { } timeout && timeout > TimeSpan.Zero)
            cts.CancelAfter(timeout);

        int received;
        try
        {
            received = await _connection.Socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Finalize(ConnectionStatus.Cancelled, "receive cancelled");
                throw;
            }
            Finalize(ConnectionStatus.Failed, $"receive timed out after {timeoutLabel()}");
            throw new TimeoutException($"receive timed out after {timeoutLabel()}.", oce);
        }
        catch (ObjectDisposedException)
        {
            throw; // closed underneath us; stats already finalized by the closer
        }
        catch (Exception ex)
        {
            Finalize(ConnectionStatus.Failed, $"receive failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        if (received > 0)
            Interlocked.Add(ref Statistics._bytesReceived, received);
        return received;
    }

    /// <summary>
    /// Sends at most <paramref name="maxBytes"/> application bytes over this connection:
    /// <paramref name="payload"/> is chunked and the final chunk is limited to the
    /// remaining size, so the connection never carries more than maxBytes (byte-capped
    /// transfers, e.g. the CLI's <c>transfer --bytes</c>). Returns the number of bytes
    /// actually sent, which may be less than maxBytes if the peer shuts down early.
    /// </summary>
    public async Task<long> SendUpToAsync(
        ReadOnlyMemory<byte> payload, long maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        long sent = 0;
        while (sent < maxBytes)
        {
            int chunk = (int)Math.Min(payload.Length, maxBytes - sent);
            int n = await SendAsync(payload.Slice(0, chunk), cancellationToken).ConfigureAwait(false);
            if (n <= 0) break; // Peer shut down; report the partial total.
            sent += n;
        }
        return sent;
    }

    /// <summary>
    /// Half-closes the send direction (sends a TCP FIN) <b>without</b> finalizing the
    /// connection, so the receive side keeps draining. A relay uses this to propagate an
    /// inbound EOF to the upstream peer while still forwarding the upstream's reply.
    /// No-op once the connection has been closed, failed or cancelled.
    /// </summary>
    public void ShutdownSend()
    {
        if (Volatile.Read(ref _finalized) != 0) return;
        try { _connection.Socket.Shutdown(SocketShutdown.Send); }
        catch (Exception) { /* socket already broken or closed */ }
    }

    /// <summary>Closes the connection gracefully (initiates TCP shutdown) and records Closed.</summary>
    public void Close() => Finalize(ConnectionStatus.Closed, null);

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Records the connection's current RTT (VELO-102). An unknown result keeps the last
    /// measured value. Observability only, so no sampler failure may reach the traffic path.
    /// </summary>
    internal void RefreshTcpRtt()
    {
        try
        {
            if (_rttSampler.TrySample(_connection.Socket) is { } rtt && rtt > TimeSpan.Zero)
                Statistics.TcpRtt = rtt;
        }
        catch (Exception) { /* fail open: the RTT stays unknown or at its last value */ }
    }

    private void Finalize(ConnectionStatus status, string? reason)
    {
        if (Interlocked.Exchange(ref _finalized, 1) != 0) return;
        RefreshTcpRtt(); // last chance: the socket is gone after this method
        Statistics.Status = status;
        Statistics.FailureReason = reason;
        Statistics.EndedAtUtc = DateTimeOffset.UtcNow;
        try { _connection.Socket.Shutdown(SocketShutdown.Both); }
        catch (Exception) { /* socket already broken or closed */ }
        _connection.Dispose();
        _onClosed(this);
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _finalized) != 0)
            throw new ObjectDisposedException(nameof(EngineConnection), "The connection is closed.");
    }

    private string timeoutLabel() =>
        (_options.OperationTimeout ?? TimeSpan.Zero).ToString();
}
