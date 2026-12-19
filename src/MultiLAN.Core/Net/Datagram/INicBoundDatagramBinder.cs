using System.Net;

namespace MultiLAN.Core.Net.Datagram;

/// <summary>
/// Seam for opening NIC-pinned UDP flows. The production implementation is
/// <see cref="NicBoundDatagramBinder"/>; consumers depend on this interface so tests can
/// inject scripted doubles (injected failures, timeouts, cancellations) without real
/// network conditions — the datagram counterpart of <see cref="INicBoundConnector"/>.
/// </summary>
public interface INicBoundDatagramBinder
{
    /// <summary>
    /// Opens a UDP flow pinned to <paramref name="binding"/> and connected to
    /// <paramref name="remote"/>. Binding is synchronous because UDP <c>connect()</c> sets
    /// the default peer and source filter without a network round trip (no handshake).
    /// The binding's address family must match <paramref name="remote"/>'s.
    /// </summary>
    /// <param name="id">Caller-assigned flow id recorded on the statistics (0 when unused).</param>
    INicBoundDatagramFlow Bind(NicBinding binding, IPEndPoint remote, int id = 0);
}
