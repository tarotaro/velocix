using System.Net;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// A single NIC-pinned UDP flow: a <c>connect()</c>-ed datagram socket bound to one
/// adapter's source IP and egress interface. One flow = one 5-tuple, mirroring the TCP
/// "one connection = one NIC" contract; a single UDP flow is never split across NICs
/// (docs/adr/0009 decisions 1 and 3).
///
/// This is the seam the future UDP flow engine and the tests depend on, so scripted
/// doubles can exercise send/receive/timeout/cancellation deterministically without real
/// network conditions (the same pattern as <see cref="INicBoundConnector"/> for TCP).
/// </summary>
public interface INicBoundDatagramFlow : IDisposable
{
    /// <summary>The NIC binding this flow is pinned to.</summary>
    NicBinding Binding { get; }

    /// <summary>The remote endpoint this flow sends to / receives from.</summary>
    IPEndPoint Remote { get; }

    /// <summary>Live statistics for this flow.</summary>
    DatagramFlowStatistics Statistics { get; }

    /// <summary>True once the flow has been closed, failed or cancelled.</summary>
    bool IsClosed { get; }

    /// <summary>
    /// Sends one datagram to the connected remote and returns the number of bytes the
    /// socket accepted. A positive <paramref name="timeout"/> bounds the operation: a
    /// timeout fails with <see cref="TimeoutException"/> and terminates the flow; caller
    /// cancellation throws <see cref="OperationCanceledException"/> and terminates the flow
    /// (docs/adr/0003 cancel/timeout contract, carried to UDP by docs/adr/0009 decision 4).
    /// </summary>
    ValueTask<int> SendAsync(
        ReadOnlyMemory<byte> datagram, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Receives one datagram into <paramref name="buffer"/> and returns the number of bytes
    /// read. A positive <paramref name="timeout"/> acts as the idle timeout: expiry fails
    /// with <see cref="TimeoutException"/> and terminates the flow; caller cancellation
    /// throws <see cref="OperationCanceledException"/> and terminates the flow.
    /// </summary>
    ValueTask<int> ReceiveAsync(
        Memory<byte> buffer, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>Closes the flow locally (socket teardown) and records <see cref="DatagramFlowStatus.Closed"/>.</summary>
    void Close();
}
