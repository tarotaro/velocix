namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// A complete snapshot of the per-user WinINET connection proxy configuration — exactly the
/// settings that normally-launched Chrome / Edge read (the "Internet Options" / Windows
/// "Proxy" page). This is the single unit VELOCIX backs up before it changes anything and
/// restores verbatim afterwards (VELO-54).
///
/// It mirrors the WinINET <c>INTERNET_PER_CONN_OPTION</c> model:
/// <list type="bullet">
///   <item><see cref="AutoDetect"/> ⇔ <c>PROXY_TYPE_AUTO_DETECT</c> (WPAD).</item>
///   <item><see cref="AutoConfigUrl"/> ⇔ <c>PROXY_TYPE_AUTO_PROXY_URL</c> + the PAC URL.</item>
///   <item><see cref="ProxyEnabled"/> ⇔ <c>PROXY_TYPE_PROXY</c> + <see cref="ProxyServer"/> /
///   <see cref="ProxyBypass"/>.</item>
///   <item><see cref="DirectConnection"/> ⇔ <c>PROXY_TYPE_DIRECT</c> (no proxy).</item>
/// </list>
///
/// It is a value type (record) so a restored configuration can be verified against the
/// captured one by equality — the "complete match" the acceptance criteria require. String
/// fields are normalised (null ⇒ empty) so equality does not depend on how the OS reported an
/// absent value.
/// </summary>
public sealed record WinInetProxySettings
{
    /// <summary>WPAD auto-detect enabled.</summary>
    public bool AutoDetect { get; init; }

    /// <summary>PAC (auto-config) script URL; empty when none.</summary>
    public string AutoConfigUrl { get; init; } = string.Empty;

    /// <summary>A manual proxy server is enabled.</summary>
    public bool ProxyEnabled { get; init; }

    /// <summary>
    /// The proxy server string (e.g. <c>"127.0.0.1:18080"</c> or a per-scheme
    /// <c>"http=...;https=..."</c> list); empty when none.
    /// </summary>
    public string ProxyServer { get; init; } = string.Empty;

    /// <summary>The proxy bypass / exception list (semicolon separated, may contain <c>&lt;local&gt;</c>); empty when none.</summary>
    public string ProxyBypass { get; init; } = string.Empty;

    /// <summary>
    /// "Direct connection (no proxy)" is selected. A well-formed WinINET config always has
    /// exactly one of direct / proxy / auto active, but the OS may report the direct bit
    /// alongside others, so this is captured and restored as-is rather than inferred.
    /// </summary>
    public bool DirectConnection { get; init; } = true;

    /// <summary>A plain "no proxy, direct connection" configuration.</summary>
    public static WinInetProxySettings Direct { get; } = new() { DirectConnection = true };

    /// <summary>True when nothing beyond a direct connection is configured (no manual proxy, PAC or auto-detect).</summary>
    public bool IsDirectOnly => !ProxyEnabled && !AutoDetect && AutoConfigUrl.Length == 0;

    /// <summary>
    /// A VELOCIX-managed configuration: a manual proxy at <paramref name="proxyServer"/> with
    /// <paramref name="bypass"/>, and auto-detect / PAC cleared (VELOCIX owns the whole config
    /// while enabled, which is why the original is backed up first and restored on stop).
    /// </summary>
    public static WinInetProxySettings VelocixProxy(string proxyServer, string bypass) => new()
    {
        ProxyEnabled = true,
        ProxyServer = Normalize(proxyServer),
        ProxyBypass = Normalize(bypass),
        DirectConnection = false,
        AutoDetect = false,
        AutoConfigUrl = string.Empty,
    };

    /// <summary>
    /// Parameterless constructor. String properties are kept non-null (empty by default) via
    /// their initialisers and <see cref="Normalize"/> on the factory, so record equality never
    /// depends on a null-vs-empty difference.
    /// </summary>
    public WinInetProxySettings()
    {
    }

    private static string Normalize(string? value) => value?.Trim() ?? string.Empty;

    /// <summary>A short, credential-free one-line summary for logs and the GUI diagnostics panel.</summary>
    public string Describe()
    {
        if (ProxyEnabled && ProxyServer.Length > 0)
            return $"manual proxy '{ProxyServer}'" + (ProxyBypass.Length > 0 ? $" (bypass '{ProxyBypass}')" : string.Empty);
        if (AutoConfigUrl.Length > 0)
            return $"PAC script '{AutoConfigUrl}'";
        if (AutoDetect)
            return "auto-detect (WPAD)";
        return "direct connection (no proxy)";
    }
}
