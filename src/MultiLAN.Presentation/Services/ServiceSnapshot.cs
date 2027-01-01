using System.Diagnostics;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// One immutable view of the backing service's state at a point in time. Reuses the Core
/// <see cref="EngineStatistics"/> model as the transfer-statistics payload rather than
/// duplicating it; <see cref="Statistics"/> is null whenever no live data is available
/// (service unavailable / connecting / error).
/// </summary>
public sealed record ServiceSnapshot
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

    /// <summary>
    /// The service's NIC selection for new connections (VELO-56); null when unknown — the
    /// service is not connected, or it is older than this field (its <c>nics</c> response
    /// carries no selection). Null never means "automatic": the GUI disables the selection
    /// controls instead of implying a mode the service does not report.
    /// </summary>
    public IpcNicSelection? NicSelection { get; init; }

    /// <summary>
    /// The service-side NIC view from the last successful <c>nics</c> response (VELO-56):
    /// per-NIC health state and the candidate classification as the SERVICE sees them.
    /// Null when unavailable. The dashboard's row list stays the local inventory; this is
    /// merged in per row so disconnect/recovery (link down, cooldown, rejoin) is visible
    /// without the GUI re-implementing detection.
    /// </summary>
    public IReadOnlyList<IpcNicInfo>? ServiceNics { get; init; }

    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When this snapshot was received, on the monotonic clock (unaffected by wall-clock
    /// changes). Rates are derived from intervals between these.
    /// </summary>
    public TimeSpan MonotonicTime { get; init; } = Stopwatch.GetElapsedTime(0);

    /// <summary>
    /// Seconds the service has been up; null when unknown. Reveals a restart, after which the
    /// cumulative counters start over.
    /// </summary>
    public long? ServiceUptimeSeconds { get; init; }

    /// <summary>
    /// Changes when the service is found to have restarted (VELO-297); null when unknown. Unlike the uptime, it does
    /// not go back when overlapping observations are published in another order than the service answered them.
    /// </summary>
    public long? ServiceRunNumber { get; init; }

    /// <summary>
    /// Resource counters of the service process (VELO-103); null when not reported.
    /// </summary>
    public IpcProcessUsage? ProcessUsage { get; init; }

    /// <summary>
    /// The service's per-application rules (VELO-103); null when not connected or not supported.
    /// </summary>
    public IpcAppRulesResult? AppRules { get; init; }

    /// <summary>
    /// The service's balancing strategy, in use and saved (VELO-295); null when not connected or not supported.
    /// </summary>
    public IpcEngineStrategyResult? EngineStrategy { get; init; }

    /// <summary>
    /// Why <see cref="EngineStrategy"/> could not be read although the service is connected; null otherwise.
    /// </summary>
    public string? EngineStrategyError { get; init; }

    /// <summary>
    /// True while the connected service has not answered yet what its strategy is (VELO-297); the other values do not wait for it.
    /// </summary>
    public bool IsEngineStrategyPending { get; init; }

    /// <summary>True when live statistics are present and can be shown as real data.</summary>
    public bool HasLiveStatistics => Availability == ServiceAvailability.Connected && Statistics is not null;

    /// <summary>An unavailable snapshot with an optional diagnostic reason.</summary>
    public static ServiceSnapshot Unavailable(string? detail = null) => new()
    {
        Availability = ServiceAvailability.Unavailable,
        IsAccelerationActive = false,
        Detail = detail,
        Statistics = null,
    };
}
