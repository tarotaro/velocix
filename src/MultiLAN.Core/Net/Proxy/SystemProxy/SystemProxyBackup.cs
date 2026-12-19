using System.Text.Json.Serialization;

namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// The durable record VELOCIX writes <b>before</b> it changes the WinINET proxy, so the
/// user's original configuration can always be restored — on explicit stop, on app/service
/// exit, on uninstall, and (because it is persisted to disk) even after a crash on the next
/// start (VELO-54). Its presence is also what marks the proxy as "currently managed by
/// VELOCIX": no backup ⇒ not managed.
/// </summary>
public sealed record SystemProxyBackup
{
    /// <summary>The user's proxy configuration exactly as it was before VELOCIX changed it.</summary>
    public required WinInetProxySettings Original { get; init; }

    /// <summary>
    /// The proxy server string VELOCIX applied (e.g. <c>"127.0.0.1:18080"</c>). Used to tell a
    /// still-VELOCIX config apart from a foreign change that happened while we were managing it
    /// (drift detection) without guessing.
    /// </summary>
    public required string AppliedProxyServer { get; init; }

    /// <summary>When the original was captured (UTC). Shown in the GUI / diagnostics.</summary>
    public required DateTimeOffset CapturedAt { get; init; }

    /// <summary>Schema version of the on-disk backup, so a future format change can be detected.</summary>
    [JsonPropertyName("schema")]
    public int Schema { get; init; } = 1;
}
