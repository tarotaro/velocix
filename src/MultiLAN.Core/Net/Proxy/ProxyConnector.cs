using System.Net;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// An <see cref="INicBoundConnector"/> that dials a forward proxy over a NIC-pinned socket
/// and then tunnels to the real target via an <see cref="ITcpProxyNegotiator"/>. It wraps
/// an inner connector (the production <see cref="NicBoundConnector"/>, or a test double),
/// so NIC binding + IP_UNICAST_IF behaviour is unchanged — the egress NIC still carries
/// the proxy connection.
///
/// The <paramref name="timeout"/> the engine supplies bounds the whole connect+handshake
/// as a single deadline, matching <see cref="NicBoundConnector"/>'s per-attempt timeout
/// contract: a timeout surfaces as <see cref="OperationCanceledException"/> (classified by
/// the engine as a retryable timeout), caller cancellation propagates, and any failure
/// disposes the socket so nothing leaks.
/// </summary>
public sealed class ProxyConnector : INicBoundConnector
{
    private readonly INicBoundConnector _inner;
    private readonly ITcpProxyNegotiator _negotiator;
    private readonly IPEndPoint _proxyEndPoint;

    public ProxyConnector(INicBoundConnector inner, ITcpProxyNegotiator negotiator, IPEndPoint proxyEndPoint)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _negotiator = negotiator ?? throw new ArgumentNullException(nameof(negotiator));
        _proxyEndPoint = proxyEndPoint ?? throw new ArgumentNullException(nameof(proxyEndPoint));
    }

    public async Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(remote);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        NicBoundConnection? connection = null;
        try
        {
            // Dial the PROXY over the pinned NIC (not the final target).
            connection = await _inner.ConnectAsync(binding, _proxyEndPoint, timeout, deadline.Token).ConfigureAwait(false);
            // Upgrade the pinned socket into a tunnel to the real target.
            await _negotiator.NegotiateAsync(connection.Socket, remote, deadline.Token).ConfigureAwait(false);
            return connection;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            connection?.Dispose();
            // Normalize to the inner connector's timeout shape: a non-caller cancellation
            // is a per-attempt timeout the engine should classify as retryable.
            throw new OperationCanceledException(
                $"proxy connect/handshake via {_negotiator.Scheme} timed out after {timeout}");
        }
        catch
        {
            connection?.Dispose();
            throw;
        }
    }
}
