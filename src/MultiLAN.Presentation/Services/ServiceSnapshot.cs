using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// One immutable view of the backing service's state at a point in time. Reuses the Core
/// <see cref="EngineStatistics"/> model as the transfer-statistics payload rather than
/// duplicating it; <see cref="Statistics"/> is null whenever no live data is available
/// (service unavailable / connecting / error).
/// </summary>
public sealed class ServiceSnapshot
{
    public required ServiceAvailability Availability { get; init; }

    /// <summary>True only when the service reports acceleration is actively running.</summary>
    public bool IsAccelerationActive { get; init; }

    /// <summary>Optional human-readable detail (e.g. why the service is unavailable).</summary>
    public string? Detail { get; init; }

    /// <summary>Live engine statistics (per-NIC and totals); null when unavailable.</summary>
    public EngineStatistics? Statistics { get; init; }

    /// <summary>
    /// State of the service-hosted local proxy (VELO-31); null when unknown (not connected)
    /// or when the service does not support proxy control (see <see cref="ProxyControlSupported"/>).
    /// </summary>
    public IpcProxyStatusResult? Proxy { get; init; }

    /// <summary>
    /// True when the connected service implements the proxy-control methods. An older service
    /// answers them with UnknownMethod; the GUI then hides/disables the proxy toggle.
    /// </summary>
    public bool ProxyControlSupported { get; init; }

    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>True when live statistics are present and can be shown as real data.</summary>
    public bool HasLiveStatistics => Availability == ServiceAvailability.Connected && Statistics is not null;

    /// <summary>The canonical "service not implemented yet" snapshot used as the GUI default.</summary>
    public static ServiceSnapshot Unavailable(string? detail = null) => new()
    {
        Availability = ServiceAvailability.Unavailable,
        IsAccelerationActive = false,
        Detail = detail,
        Statistics = null,
    };
}
