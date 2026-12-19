using System.Net;
using System.Net.Sockets;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Opens UDP flows pinned to a specific NIC, the datagram counterpart of
/// <see cref="NicBoundConnector"/>. A flow is a <c>Socket(Dgram, Udp)</c> that is
/// (a) bound to the adapter's source IP and (b) pinned to the egress interface with
/// *_UNICAST_IF, then <c>connect()</c>-ed to the remote so one socket carries one 5-tuple
/// flow (docs/adr/0009 decisions 1 and 3).
///
/// This binder performs no NIC selection, retry or health logic — that belongs to the
/// injectable strategies reused at the engine layer (ADR 0003/0008, ADR 0009 split #2).
/// It leaves the existing TCP path and CLI defaults untouched.
/// </summary>
public sealed class NicBoundDatagramBinder : INicBoundDatagramBinder
{
    private readonly bool _applyUnicastInterface;

    public NicBoundDatagramBinder(bool applyUnicastInterface = true)
    {
        _applyUnicastInterface = applyUnicastInterface;
    }

    public INicBoundDatagramFlow Bind(NicBinding binding, IPEndPoint remote, int id = 0)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(remote);

        if (binding.Family != remote.AddressFamily)
            throw new ArgumentException(
                $"binding family {binding.Family} does not match remote family {remote.AddressFamily}.",
                nameof(remote));

        var socket = new Socket(binding.Family, SocketType.Dgram, ProtocolType.Udp);
        bool unicastApplied = false;
        try
        {
            // (a) Fix the source address to this adapter.
            socket.Bind(new IPEndPoint(binding.LocalAddress, 0));

            // (b) Pin egress interface. Applied before connect so routing honours it.
            if (_applyUnicastInterface)
                unicastApplied = UnicastInterface.TryApply(socket, binding.Family, binding.InterfaceIndex);

            // Connect a UDP socket: no handshake, just sets the default peer and the
            // source filter so one socket == one 5-tuple flow.
            socket.Connect(remote);

            var statistics = new DatagramFlowStatistics
            {
                Id = id,
                NicName = binding.NicName,
                LocalAddress = binding.LocalAddress.ToString(),
                InterfaceIndex = binding.InterfaceIndex,
                RemoteEndPoint = remote.ToString(),
                UnicastInterfaceApplied = unicastApplied,
                StartedAtUtc = DateTimeOffset.UtcNow,
            };

            return new NicBoundDatagramFlow(socket, binding, remote, statistics);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
