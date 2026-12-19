namespace MultiLAN.SystemProxy;

/// <summary>
/// The single seam between VELOCIX's system-proxy logic and the real Windows settings
/// (VELO-54, docs/adr/0014). Production is <see cref="WinINETProxyStore"/> (registry +
/// wininet, Windows only); <see cref="InMemoryWinINETProxyStore"/> implements the same
/// contract for unit tests and design-time rendering, so all decision logic is testable on
/// any OS without touching a registry.
///
/// Implementations may throw for unexpected failures (registry access denied, ...); the
/// manager converts exceptions into failure results and rolls back — callers never see a
/// half-applied state.
/// </summary>
public interface IWinINETProxyStore
{
    /// <summary>Reads the six managed per-user WinINET values, presence included.</summary>
    WinINETProxySnapshot ReadCurrent();

    /// <summary>Reads the proxy-related values of both organization-policy hives (names only).</summary>
    OrganizationPolicyState ReadOrganizationPolicy();

    /// <summary>
    /// Writes <paramref name="target"/> exactly: values present in the snapshot are written
    /// with their type, values absent are DELETED (restoring "no such value" matters).
    /// The implementation orders the writes so the proxy is never briefly enabled with a
    /// stale/missing server (server first when enabling, disable first when disabling).
    /// </summary>
    void ApplyCurrent(WinINETProxySnapshot target);

    /// <summary>
    /// Best-effort broadcast that the proxy settings changed (wininet
    /// INTERNET_OPTION_SETTINGS_CHANGED / INTERNET_OPTION_REFRESH) so running apps re-read
    /// them. Failure to broadcast must never fail the operation (the settings are already
    /// written; apps also pick changes up on their own schedule).
    /// </summary>
    void NotifySettingsChanged();
}