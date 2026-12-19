using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Production <see cref="INicBoundDatagramFlow"/>: a <c>connect()</c>-ed UDP socket pinned
/// to a NIC by (a) binding the socket to the adapter's source IP and (b) applying
/// *_UNICAST_IF so egress is forced onto that interface rather than left to the routing
/// table (spec: bind alone does not guarantee the egress NIC — Phase 0 findings).
///
/// The egress-pinning effect of IP_UNICAST_IF on UDP can only be confirmed on real
/// Windows hardware with multiple physical NICs (the VELO-10 acceptance gate, ADR 0009
/// U1); loopback tests here exercise the data path and the cancel/timeout contract only.
/// </summary>
public sealed class NicBoundDatagramFlow : INicBoundDatagramFlow
{
    private readonly Socket _socket;
    private int _finalized; // 0 = open, 1 = finalized (Interlocked)

    internal NicBoundDatagramFlow(Socket socket, NicBinding binding, IPEndPoint remote, DatagramFlowStatistics statistics)
    {
        _socket = socket;
        Binding = binding;
        Remote = remote;
        Statistics = statistics;
    }

    public NicBinding Binding { get; }
    public IPEndPoint Remote { get; }
    public DatagramFlowStatistics Statistics { get; }
    public bool IsClosed => Volatile.Read(ref _finalized) != 0;

    public async ValueTask<int> SendAsync(
        ReadOnlyMemory<byte> datagram, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } t && t > TimeSpan.Zero)
            cts.CancelAfter(t);

        int sent;
        try
        {
            sent = await _socket.SendAsync(datagram, SocketFlags.None, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Finalize(DatagramFlowStatus.Cancelled, "send cancelled");
                throw;
            }
            Finalize(DatagramFlowStatus.Failed, $"send timed out after {Label(timeout)}");
            throw new TimeoutException($"send timed out after {Label(timeout)}.", oce);
        }
        catch (ObjectDisposedException)
        {
            throw; // closed underneath us; stats already finalized by the closer
        }
        catch (Exception ex)
        {
            Finalize(DatagramFlowStatus.Failed, $"send failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        Interlocked.Increment(ref Statistics._datagramsSent);
        Interlocked.Add(ref Statistics._bytesSent, sent);
        return sent;
    }

    public async ValueTask<int> ReceiveAsync(
        Memory<byte> buffer, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } t && t > TimeSpan.Zero)
            cts.CancelAfter(t);

        int received;
        try
        {
            received = await _socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Finalize(DatagramFlowStatus.Cancelled, "receive cancelled");
                throw;
            }
            Finalize(DatagramFlowStatus.Failed, $"receive timed out after {Label(timeout)}");
            throw new TimeoutException($"receive timed out after {Label(timeout)}.", oce);
        }
        catch (ObjectDisposedException)
        {
            throw; // closed underneath us; stats already finalized by the closer
        }
        catch (Exception ex)
        {
            Finalize(DatagramFlowStatus.Failed, $"receive failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        Interlocked.Increment(ref Statistics._datagramsReceived);
        Interlocked.Add(ref Statistics._bytesReceived, received);
        return received;
    }

    public void Close() => Finalize(DatagramFlowStatus.Closed, null);

    public void Dispose() => Close();

    private void Finalize(DatagramFlowStatus status, string? reason)
    {
        if (Interlocked.Exchange(ref _finalized, 1) != 0) return;
        Statistics.Status = status;
        Statistics.FailureReason = reason;
        Statistics.EndedAtUtc = DateTimeOffset.UtcNow;
        _socket.Dispose();
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _finalized) != 0)
            throw new ObjectDisposedException(nameof(NicBoundDatagramFlow), "The datagram flow is closed.");
    }

    private static string Label(TimeSpan? timeout) => (timeout ?? TimeSpan.Zero).ToString();
}
