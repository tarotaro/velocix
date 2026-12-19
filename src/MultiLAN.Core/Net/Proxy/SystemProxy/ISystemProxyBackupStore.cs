namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// Durable store for the one <see cref="SystemProxyBackup"/> that captures the user's
/// pre-VELOCIX WinINET proxy configuration (VELO-54). Persisting the backup is what lets
/// <see cref="SystemProxyManager"/> restore the original settings even after a crash, on the
/// next start — the backup is saved <i>before</i> the proxy is changed and cleared only after
/// a verified restore.
/// </summary>
public interface ISystemProxyBackupStore
{
    /// <summary>The persisted backup, or null when none exists (i.e. VELOCIX is not managing the proxy).</summary>
    SystemProxyBackup? Load();

    /// <summary>Persists <paramref name="backup"/> durably, replacing any previous one.</summary>
    void Save(SystemProxyBackup backup);

    /// <summary>Removes the persisted backup. Idempotent (no-op when none exists).</summary>
    void Clear();
}
