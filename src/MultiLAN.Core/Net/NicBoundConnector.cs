using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net;

/// <summary>Outcome of opening a NIC-pinned TCP connection.</summary>
public sealed class NicBoundConnection : IDisposable
{
    internal SocketOperations Operations { get; init; } = SocketOperations.Default;
    public required Socket Socket { get; init; }
    public required NicBinding Binding { get; init; }

    /// <summary>True when IP_UNICAST_IF / IPV6_UNICAST_IF was accepted by the OS for this socket.</summary>
    public required bool UnicastInterfaceApplied { get; init; }

    public IPEndPoint? LocalEndPoint => Socket.LocalEndPoint as IPEndPoint;

    public void Dispose() => Socket.Dispose();
}

internal class SocketOperations
{
    internal static readonly SocketOperations Default = new();

    internal virtual ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> buffer, CancellationToken token)
        => socket.SendAsync(buffer, SocketFlags.None, token);

    internal virtual ValueTask<int> ReceiveAsync(Socket socket, Memory<byte> buffer, CancellationToken token)
        => socket.ReceiveAsync(buffer, SocketFlags.None, token);
}

/// <summary>
/// Opens TCP connections pinned to a specific NIC by (a) binding the socket to the
/// adapter's source IP and (b) applying *_UNICAST_IF so egress is forced onto that
/// interface rather than left to the routing table (spec requirement: bind alone is
/// not sufficient to guarantee the egress NIC).
/// </summary>
public sealed class NicBoundConnector : INicBoundConnector
{
    private readonly bool _applyUnicastInterface;

    public NicBoundConnector(bool applyUnicastInterface = true)
    {
        _applyUnicastInterface = applyUnicastInterface;
    }

    public async Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(remote);

        var socket = new Socket(binding.Family, SocketType.Stream, ProtocolType.Tcp);
        bool unicastApplied = false;
        try
        {
            // (a) Fix the source address to this adapter.
            socket.Bind(new IPEndPoint(binding.LocalAddress, 0));

            // (b) Pin egress interface. Applied before Connect so routing honours it.
            if (_applyUnicastInterface)
                unicastApplied = UnicastInterface.TryApply(socket, binding.Family, binding.InterfaceIndex);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await socket.ConnectAsync(remote, timeoutCts.Token).ConfigureAwait(false);

            return new NicBoundConnection
            {
                Socket = socket,
                Binding = binding,
                UnicastInterfaceApplied = unicastApplied,
            };
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
