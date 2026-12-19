using System.Net;

namespace MultiLAN.Core.Net;

/// <summary>
/// Seam for opening NIC-pinned TCP connections. The production implementation is
/// <see cref="NicBoundConnector"/>; the Phase 2 engine depends on this interface so
/// tests can inject scripted doubles (injected failures, timeouts, cancellations)
/// without depending on real network conditions.
/// </summary>
public interface INicBoundConnector
{
    Task<NicBoundConnection> ConnectAsync(
        NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken);
}
