namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// Read/write seam over the live per-user WinINET proxy configuration (VELO-54). The real
/// implementation (Windows, user context) talks to WinINET
/// (<c>InternetQueryOption</c> / <c>InternetSetOption</c> with
/// <c>INTERNET_OPTION_PER_CONNECTION_OPTION</c>) so the change lands in the same per-user
/// settings that already-running Chrome / Edge honour, needs no administrator rights, and is
/// confined to the WinINET proxy — it never touches routes, DNS, adapters or the firewall.
///
/// Keeping this an interface lets <see cref="SystemProxyManager"/> — the backup / apply /
/// restore / conflict state machine, which is the security-critical part — be exercised in
/// full on any OS with an in-memory fake (<see cref="InMemorySystemProxyStore"/>).
/// </summary>
public interface ISystemProxyStore
{
    /// <summary>
    /// True when the OS supports WinINET proxy changes and this process can make them
    /// (Windows, user context). False everywhere else — the manager then refuses to apply and
    /// reports it rather than pretending to have changed a setting.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// True when an administrator / group policy owns the proxy configuration (the WinINET
    /// "proxy settings are managed by your organization" state). VELOCIX must not fight a
    /// policy: when this is true the manager reports a conflict and changes nothing.
    /// </summary>
    bool IsManagedByPolicy { get; }

    /// <summary>Reads the current per-user WinINET proxy configuration. Never returns null.</summary>
    WinInetProxySettings Read();

    /// <summary>
    /// Writes <paramref name="settings"/> as the per-user WinINET proxy configuration and
    /// notifies running apps so new connections pick it up. Throws
    /// <see cref="SystemProxyStoreException"/> if the write cannot be completed (the manager
    /// turns that into a reported failure, never a silent half-change).
    /// </summary>
    void Write(WinInetProxySettings settings);
}

/// <summary>A WinINET proxy read/write could not be completed; carries a credential-free reason.</summary>
public sealed class SystemProxyStoreException : Exception
{
    public SystemProxyStoreException(string message, Exception? inner = null) : base(message, inner) { }
}
