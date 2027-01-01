using MultiLAN.Core.Net.Proxy.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// The real <see cref="ISystemProxyControl"/>: a thin adapter over Core's
/// <see cref="SystemProxyManager"/>. It adds no policy of its own — consent, backup-before-change,
/// conflict safety and exact restore all live in the manager — it only projects the manager onto
/// the presentation seam and reports support via the live status.
/// </summary>
public sealed class SystemProxyManagerControl : ISystemProxyControl
{
    private readonly SystemProxyManager _manager;

    public SystemProxyManagerControl(SystemProxyManager manager)
        => _manager = manager ?? throw new ArgumentNullException(nameof(manager));

    public bool IsSupported => _manager.GetStatus().Available;

    public SystemProxyStatus GetStatus() => _manager.GetStatus();

    public SystemProxyApplyResult Enable(string proxyServer, bool userConsent) => _manager.Apply(proxyServer, userConsent);

    public SystemProxyApplyResult EnableAfterStartConsent(string endpoint) =>
        _manager.Apply(endpoint, userConsent: true, consentToPauseAutoDetect: true);

    public SystemProxyRestoreResult Disable() => _manager.Restore();
}
