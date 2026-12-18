using System.Net.Sockets;
using MultiLAN.Core.Engine;

namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// Shared bidirectional byte pump between an accepted inbound <see cref="Socket"/> (the
/// local client) and an <see cref="EngineConnection"/> (the NIC-pinned upstream opened by
/// the connection engine). Extracted from <see cref="TcpRelayListener"/> (VELO-13) so the
/// listen-side relay and the forward-proxy server (VELO-29) share one proven
/// half-close / idle-timeout / cancel-on-error implementation rather than two copies.
///
/// Semantics (unchanged from ADR 0006):
/// <list type="bullet">
///   <item>Each direction is pumped independently; a clean EOF on one direction half-closes
///   the other side's send direction (propagating the FIN) and lets the remaining direction
///   drain, instead of tearing the whole connection down.</item>
///   <item>Any error on either direction cancels a shared linked token so both directions
///   abort together.</item>
///   <item>An optional idle timeout is applied per read/write op to ALL FOUR directions
///   (client receive/send and upstream receive/send), so a stall in any single direction
///   cannot keep a dead connection alive.</item>
///   <item>Payload content is never logged, counted beyond raw byte totals, or surfaced in
///   exceptions. An established connection is never migrated to another NIC mid-stream.</item>
/// </list>
/// The pump does not own or close either endpoint; the caller disposes them.
/// </summary>
internal static class DuplexRelayPump
{
    /// <param name="client">The accepted inbound socket (local side).</param>
    /// <param name="upstream">The NIC-pinned upstream connection opened by the engine.</param>
    /// <param name="bufferSize">Per-direction copy buffer size, in bytes.</param>
    /// <param name="idleTimeout">
    /// Optional per-op inactivity timeout applied to every direction; null disables it.
    /// </param>
    /// <param name="onClientToUpstream">Invoked with the byte count of each client→upstream chunk.</param>
    /// <param name="onUpstreamToClient">Invoked with the byte count of each upstream→client chunk.</param>
    /// <param name="shutdownToken">Cancelled by the caller to abort the relay (e.g. on dispose).</param>
    public static async Task RunAsync(
        Socket client,
        EngineConnection upstream,
        int bufferSize,
        TimeSpan? idleTimeout,
        Action<int> onClientToUpstream,
        Action<int> onUpstreamToClient,
        CancellationToken shutdownToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);

        Task clientToUpstream = PumpClientToUpstreamAsync(client, upstream, bufferSize, idleTimeout, onClientToUpstream, linked);
        Task upstreamToClient = PumpUpstreamToClientAsync(upstream, client, bufferSize, idleTimeout, onUpstreamToClient, linked);
        await Task.WhenAll(clientToUpstream, upstreamToClient).ConfigureAwait(false);
    }

    private static async Task PumpClientToUpstreamAsync(
        Socket client, EngineConnection upstream, int bufferSize, TimeSpan? idleTimeout,
        Action<int> onProgress, CancellationTokenSource linked)
    {
        var buffer = new byte[bufferSize];
        try
        {
            while (true)
            {
                int n = await ReceiveFromSocketAsync(client, buffer, idleTimeout, linked.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    upstream.ShutdownSend();
                    return;
                }

                await SendToUpstreamAsync(upstream, buffer.AsMemory(0, n), idleTimeout, linked.Token).ConfigureAwait(false);
                onProgress(n);
            }
        }
        catch (Exception)
        {
            Cancel(linked);
        }
    }

    private static async Task PumpUpstreamToClientAsync(
        EngineConnection upstream, Socket client, int bufferSize, TimeSpan? idleTimeout,
        Action<int> onProgress, CancellationTokenSource linked)
    {
        var buffer = new byte[bufferSize];
        try
        {
            while (true)
            {
                int n = await ReceiveFromUpstreamAsync(upstream, buffer, idleTimeout, linked.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    TryShutdownSend(client);
                    return;
                }

                await SendToSocketAsync(client, buffer.AsMemory(0, n), idleTimeout, linked.Token).ConfigureAwait(false);
                onProgress(n);
            }
        }
        catch (Exception)
        {
            Cancel(linked);
        }
    }

    private static async Task<int> ReceiveFromSocketAsync(Socket socket, Memory<byte> buffer, TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (idleTimeout is not { } idle)
            return await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opCts.CancelAfter(idle);
        return await socket.ReceiveAsync(buffer, SocketFlags.None, opCts.Token).ConfigureAwait(false);
    }

    private static async Task<int> ReceiveFromUpstreamAsync(EngineConnection upstream, Memory<byte> buffer, TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (idleTimeout is not { } idle)
            return await upstream.ReceiveAsync(buffer, ct).ConfigureAwait(false);

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opCts.CancelAfter(idle);
        return await upstream.ReceiveAsync(buffer, opCts.Token).ConfigureAwait(false);
    }

    private static async Task SendToSocketAsync(Socket socket, ReadOnlyMemory<byte> data, TimeSpan? idleTimeout, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent;
            if (idleTimeout is { } idle)
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                opCts.CancelAfter(idle);
                sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, opCts.Token).ConfigureAwait(false);
            }
            else
            {
                sent = await socket.SendAsync(data.Slice(offset), SocketFlags.None, ct).ConfigureAwait(false);
            }

            if (sent <= 0) throw new IOException("client accepted no bytes.");
            offset += sent;
        }
    }

    private static async Task SendToUpstreamAsync(EngineConnection upstream, ReadOnlyMemory<byte> data, TimeSpan? idleTimeout, CancellationToken ct)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int sent;
            if (idleTimeout is { } idle)
            {
                using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                opCts.CancelAfter(idle);
                sent = await upstream.SendAsync(data.Slice(offset), opCts.Token).ConfigureAwait(false);
            }
            else
            {
                sent = await upstream.SendAsync(data.Slice(offset), ct).ConfigureAwait(false);
            }

            if (sent <= 0) throw new IOException("upstream accepted no bytes.");
            offset += sent;
        }
    }

    private static void Cancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* relay already torn down */ }
    }

    private static void TryShutdownSend(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (Exception) { /* already closed/broken */ }
    }
}
