using MultiLAN.Core.Net.Proxy.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// The presentation seam over VELO-54's system-proxy state machine (<see cref="SystemProxyManager"/>):
/// read the current state, enable "browser acceleration" (point the per-user WinINET proxy at the
/// loopback proxy, after consent), and stop/restore the user's original configuration.
///
/// Keeping this an interface lets the browser-acceleration view model be unit-tested on any OS
/// (with a fake) while the desktop supplies the real manager built over the Windows WinINET store.
/// Every method is non-throwing: outcomes are returned, never raised.
/// </summary>
public interface ISystemProxyControl
{
    /// <summary>
    /// True when WinINET proxy changes are possible in this process (Windows, user context).
    /// False everywhere else — the view model then shows the feature as unavailable instead of
    /// pretending it could change a Windows setting.
    /// </summary>
    bool IsSupported { get; }

    /// <summary>Reads where the integration currently stands (managed / drifted / live config), without changing anything.</summary>
    SystemProxyStatus GetStatus();

    /// <summary>
    /// Enables browser acceleration by pointing the per-user WinINET proxy at
    /// <paramref name="proxyServer"/> after capturing the original configuration. Requires
    /// <paramref name="userConsent"/>; refuses on any pre-existing proxy/PAC/policy conflict.
    /// </summary>
    SystemProxyApplyResult Enable(string proxyServer, bool userConsent);

    /// <summary>Only after the combined start dialog explicitly covers pausing WPAD.</summary>
    SystemProxyApplyResult EnableAfterStartConsent(string endpoint) => Enable(endpoint, true);

    /// <summary>Stops browser acceleration and restores the user's original WinINET configuration.</summary>
    SystemProxyRestoreResult Disable();
}
