namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// The backup / apply / restore / conflict state machine behind VELOCIX's one-click browser
/// acceleration (VELO-54). It lets normally-launched Chrome / Edge use the loopback proxy by
/// pointing the per-user WinINET proxy at it — but only after capturing and persisting the
/// user's original configuration, and only with explicit consent.
///
/// Guarantees (the acceptance criteria):
/// <list type="bullet">
///   <item><b>Consent required.</b> <see cref="Apply"/> changes nothing unless
///   <c>userConsent</c> is true.</item>
///   <item><b>Back up first.</b> The original WinINET configuration (enabled/disabled, server,
///   bypass, PAC, auto-detect) is captured and persisted <i>before</i> any change, so it can
///   be restored on stop, exit, uninstall, or after a crash on the next start.</item>
///   <item><b>Conflict-safe.</b> If a non-VELOCIX proxy, a PAC script, auto-detect, or an
///   organization policy already owns the proxy, VELOCIX stops and reports the live
///   configuration instead of overwriting it.</item>
///   <item><b>Exact restore.</b> <see cref="Restore"/> writes the captured configuration back
///   and re-reads to confirm a complete match; on mismatch it keeps the backup for a retry and
///   does not overwrite the live configuration further.</item>
///   <item><b>Narrow scope.</b> Only the WinINET proxy is touched — never routes, DNS,
///   adapters or the firewall (enforced by the <see cref="ISystemProxyStore"/> contract).</item>
/// </list>
///
/// It is safe to construct at startup: it adopts any persisted backup (crash recovery) without
/// changing anything until asked.
/// </summary>
public sealed class SystemProxyManager
{
    private readonly ISystemProxyStore _store;
    private readonly ISystemProxyBackupStore _backupStore;
    private readonly TimeProvider _time;
    private readonly object _sync = new();

    /// <summary>
    /// A conservative bypass list so the proxy process, loopback and local names are never
    /// routed through the proxy itself (avoids a proxy loop); LAN / VPN / Tailscale exclusion is
    /// handled by the loopback proxy's own destination policy (it connects those directly).
    /// </summary>
    public const string DefaultBypass = "localhost;127.0.0.1;<local>";

    public SystemProxyManager(
        ISystemProxyStore store,
        ISystemProxyBackupStore backupStore,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Reads the current state without changing anything (for the GUI / tray / diagnostics).
    /// Never throws: a backup-store or WinINET read failure degrades to a best-effort status
    /// (unknown current configuration) rather than propagating — the GUI/tray poll this on a
    /// timer and must not crash on a transient I/O or P/Invoke error.
    /// </summary>
    public SystemProxyStatus GetStatus()
    {
        lock (_sync)
        {
            SystemProxyBackup? backup = TryLoadBackup();
            if (!_store.IsAvailable)
                return new SystemProxyStatus(false, backup is not null, backup?.AppliedProxyServer ?? string.Empty,
                    Drifted: false, Current: null, backup?.CapturedAt);

            WinInetProxySettings? current;
            try
            {
                current = _store.Read();
            }
            catch (SystemProxyStoreException)
            {
                // Live read failed but changes are nominally available; report what we know
                // (managed state from the backup) without a current snapshot or a drift claim.
                return new SystemProxyStatus(true, backup is not null, backup?.AppliedProxyServer ?? string.Empty,
                    Drifted: false, Current: null, backup?.CapturedAt);
            }

            bool managed = backup is not null;
            bool drifted = managed &&
                !(current.ProxyEnabled && string.Equals(current.ProxyServer, backup!.AppliedProxyServer, StringComparison.OrdinalIgnoreCase));
            return new SystemProxyStatus(true, managed, backup?.AppliedProxyServer ?? string.Empty, drifted, current, backup?.CapturedAt);
        }
    }

    /// <summary>
    /// Points the per-user WinINET proxy at <paramref name="proxyServer"/> (e.g.
    /// <c>"127.0.0.1:18080"</c>), after capturing the original configuration. Idempotent. The
    /// outcome (applied / already applied / consent / conflict / unavailable / failed /
    /// verify-failed) is returned rather than thrown — including backup-store I/O failures, which
    /// map to <see cref="SystemProxyApplyOutcome.Failed"/>. The only exception it raises is an
    /// <see cref="ArgumentException"/> for an empty <paramref name="proxyServer"/> (a programming
    /// error, not a runtime condition).
    /// </summary>
    public SystemProxyApplyResult Apply(string proxyServer, bool userConsent, bool consentToPauseAutoDetect = false)
    {
        if (string.IsNullOrWhiteSpace(proxyServer))
            throw new ArgumentException("A proxy server endpoint is required.", nameof(proxyServer));
        proxyServer = proxyServer.Trim();

        lock (_sync)
        {
            if (!userConsent)
            {
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.ConsentRequired,
                    SystemProxyConflictKind.None, null, null,
                    "ブラウザ高速化の有効化には利用者の明示的な同意が必要です。設定は変更していません。");
            }

            if (!_store.IsAvailable)
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Unavailable,
                    SystemProxyConflictKind.None, null, null,
                    "この環境ではWindowsのプロキシ設定（WinINET）を変更できません。設定は変更していません。");

            if (_store.IsManagedByPolicy)
            {
                WinInetProxySettings currentPolicy = SafeRead();
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Conflict,
                    SystemProxyConflictKind.OrganizationPolicy, currentPolicy, null,
                    "プロキシ設定が組織のポリシーで管理されています。上書きせず停止しました。現在の設定: " + currentPolicy.Describe());
            }

            if (!TryLoadBackup(out SystemProxyBackup? backup))
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
                    SystemProxyConflictKind.None, null, null,
                    "退避済みのプロキシ設定を読み取れませんでした。安全のため設定は変更していません。再試行してください。");

            WinInetProxySettings current;
            try { current = _store.Read(); }
            catch (SystemProxyStoreException ex) { return Fail(ex); }
            WinInetProxySettings desired = WinInetProxySettings.VelocixProxy(proxyServer, DefaultBypass);

            if (backup is not null)
            {
                // Already managing. Re-assert our proxy (handles drift and endpoint changes)
                // without re-capturing a foreign value as the "original".
                if (current == desired)
                    return new SystemProxyApplyResult(SystemProxyApplyOutcome.AlreadyApplied,
                        SystemProxyConflictKind.None, current, current,
                        "ブラウザ高速化は既に有効です（" + proxyServer + "）。");

                try
                {
                    _store.Write(desired);
                }
                catch (SystemProxyStoreException ex)
                {
                    return Fail(ex);
                }

                // Honest verification: confirm our proxy actually took effect before reporting
                // success (symmetric with Restore). The backup is kept so the user can restore.
                if (!VerifyApplied(desired, out WinInetProxySettings after))
                    return new SystemProxyApplyResult(SystemProxyApplyOutcome.VerifyFailed,
                        SystemProxyConflictKind.None, after, desired,
                        "ブラウザ高速化の適用を確認できませんでした（設定が反映されていません）。現在の設定: " + after.Describe() + "。停止して元に戻すことができます。");

                if (!string.Equals(backup.AppliedProxyServer, proxyServer, StringComparison.OrdinalIgnoreCase))
                    TrySaveBackup(backup with { AppliedProxyServer = proxyServer });
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Applied,
                    SystemProxyConflictKind.None, current, desired,
                    "ブラウザ高速化を有効化しました（" + proxyServer + "）。通常起動のChrome/Edgeは新規接続から経由します。反映されない場合はブラウザを再起動してください。");
            }

            // Not managing yet: refuse if someone else already owns the proxy.
            SystemProxyConflictKind conflict = DetectConflict(current);
            if (conflict != SystemProxyConflictKind.None &&
                !(conflict == SystemProxyConflictKind.AutoDetect && consentToPauseAutoDetect))
            {
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Conflict,
                    conflict, current, null,
                    ConflictMessage(conflict) + " 現在の設定: " + current.Describe() + "。上書きせず停止しました。");
            }

            // Persist the backup BEFORE changing anything, so a crash right after the write is
            // still recoverable on next start. If the backup cannot be persisted we must not
            // change the proxy — a change with no recoverable backup is exactly what we forbid.
            var newBackup = new SystemProxyBackup
            {
                Original = current,
                AppliedProxyServer = proxyServer,
                CapturedAt = _time.GetUtcNow(),
            };
            if (!TrySaveBackup(newBackup))
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
                    SystemProxyConflictKind.None, current, null,
                    "元の設定を退避できなかったため、プロキシ設定は変更していません。再試行してください。");

            try
            {
                _store.Write(desired);
            }
            catch (SystemProxyStoreException ex)
            {
                // A partial WinINET write can fail after changing the live configuration.
                try { if (_store.Read() == current) TryClearBackup(); }
                catch (SystemProxyStoreException) { /* retain backup for recovery */ }
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
                    SystemProxyConflictKind.None, current, null,
                    "プロキシ設定の変更に失敗しました。元の設定のままです（" + ex.Message + "）。");
            }

            // The write reported success but may not have taken (policy / silent OS refusal).
            // Keep the backup (the write may have partially landed) so Restore can recover, and
            // report honestly instead of claiming the proxy is active.
            if (!VerifyApplied(desired, out WinInetProxySettings reread))
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.VerifyFailed,
                    SystemProxyConflictKind.None, reread, desired,
                    "ブラウザ高速化の適用を確認できませんでした（設定が反映されていません）。現在の設定: " + reread.Describe() + "。停止して元に戻すことができます。");

            return new SystemProxyApplyResult(SystemProxyApplyOutcome.Applied,
                SystemProxyConflictKind.None, current, desired,
                "ブラウザ高速化を有効化しました（" + proxyServer + "）。通常起動のChrome/Edgeは新規接続から経由します。反映されない場合はブラウザを再起動してください。");
        }
    }

    /// <summary>
    /// Confirms, by re-reading, that the VELOCIX proxy actually took effect. Unlike Restore's
    /// exact-equality check this only requires the manual proxy + endpoint to match: WinINET may
    /// normalise other bits (e.g. the DIRECT flag) on write, so demanding full equality here
    /// would risk a false failure on a perfectly applied proxy.
    /// </summary>
    private bool VerifyApplied(WinInetProxySettings desired, out WinInetProxySettings after)
    {
        after = SafeRead();
        return after.ProxyEnabled && string.Equals(after.ProxyServer, desired.ProxyServer, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Restores the user's original WinINET configuration and clears the backup once a re-read
    /// confirms an exact match. Idempotent and never throws. On a verify/write failure the
    /// backup is kept (for a retry) and the live configuration is not overwritten further.
    /// </summary>
    public SystemProxyRestoreResult Restore()
    {
        lock (_sync)
        {
            if (!TryLoadBackup(out SystemProxyBackup? backup))
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed, null, null,
                    "退避済みのプロキシ設定を読み取れませんでした。退避した設定は保持しています。再試行してください。");
            if (backup is null)
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.NothingToRestore, null, null,
                    "復元する設定はありません（VELOCIXはプロキシ設定を管理していません）。");

            if (!_store.IsAvailable)
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Unavailable, null, null,
                    "この環境ではWindowsのプロキシ設定を変更できません。退避した設定は保持しています。");

            WinInetProxySettings original = backup.Original;
            if (_store.IsManagedByPolicy)
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed, null, null,
                    "Windows proxy settings are now managed by policy.");
            WinInetProxySettings live;
            try { live = _store.Read(); }
            catch (SystemProxyStoreException ex)
            {
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.VerifyFailed, original, null, ex.Message);
            }
            if (live != original && (!live.ProxyEnabled ||
                !string.Equals(live.ProxyServer, backup.AppliedProxyServer, StringComparison.OrdinalIgnoreCase)))
            {
                // Another owner took over. Never replace their settings, including on next startup.
                bool released = TryClearBackup();
                return new SystemProxyRestoreResult(released ? SystemProxyRestoreOutcome.NothingToRestore
                    : SystemProxyRestoreOutcome.Failed, null, live, "External proxy settings preserved.");
            }
            if (live != original)
            {
                // Preserve edits made while the VELOCIX endpoint was active.
                if (live.ProxyBypass != DefaultBypass) original = original with { ProxyBypass = live.ProxyBypass };
                if (live.AutoConfigUrl.Length > 0) original = original with { AutoConfigUrl = live.AutoConfigUrl };
                if (live.AutoDetect) original = original with { AutoDetect = true };
            }
            try
            {
                if (live != original) _store.Write(original);
            }
            catch (SystemProxyStoreException ex)
            {
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed, null, SafeRead(),
                    "プロキシ設定の復元に失敗しました。退避した設定は保持しています。再試行してください（" + ex.Message + "）。");
            }

            WinInetProxySettings after;
            try
            {
                after = _store.Read();
            }
            catch (SystemProxyStoreException ex)
            {
                // VELO-291 review P2-1: the restore write landed, but the verifying re-read
                // itself failed (e.g. a transient Win32 / P/Invoke error). Restore must never
                // throw and must not claim a success it cannot confirm: report an unverified
                // restore, keep the backup for a retry, and do not overwrite the live config.
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.VerifyFailed, original, null,
                    "プロキシ設定の復元結果を確認できませんでした。現在の設定は上書きせず、退避した設定を保持しています。再試行してください（" + ex.Message + "）。");
            }

            if (after != original)
            {
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.VerifyFailed, original, after,
                    "プロキシ設定の復元結果が元の設定と一致しませんでした。現在の設定は上書きせず、退避した設定を保持しています。再試行してください。");
            }

            // Verified restore succeeded; drop the backup. If clearing the marker fails the
            // live config is already correct, so the only effect is a stale "managed" marker —
            // report it as a retryable failure rather than claiming a clean restore.
            if (!TryClearBackup())
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed, original, after,
                    "元の設定への復元は完了しましたが、管理状態の記録を消去できませんでした。再試行してください。");

            return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Restored, original, after,
                "元のプロキシ設定に復元しました（" + original.Describe() + "）。");
        }
    }

    private SystemProxyApplyResult Fail(SystemProxyStoreException ex)
    {
        return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
            SystemProxyConflictKind.None, SafeRead(), null,
            "プロキシ設定の変更に失敗しました（" + ex.Message + "）。");
    }

    private WinInetProxySettings SafeRead()
    {
        try { return _store.Read(); }
        catch (SystemProxyStoreException) { return WinInetProxySettings.Direct; }
    }

    // Backup-store I/O is persistence that can fail (file locked by AV/backup software, disk
    // full, profile made read-only). The manager's "never throws" contract requires these to be
    // treated as recoverable conditions, not propagated exceptions. The caught set matches the
    // backup store's own documented failure modes.
    private SystemProxyBackup? TryLoadBackup()
    {
        try { return _backupStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private bool TryLoadBackup(out SystemProxyBackup? backup)
    {
        try { backup = _backupStore.Load(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { backup = null; return false; }
    }

    private bool TrySaveBackup(SystemProxyBackup backup)
    {
        try { _backupStore.Save(backup); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private bool TryClearBackup()
    {
        try { _backupStore.Clear(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static SystemProxyConflictKind DetectConflict(WinInetProxySettings current)
    {
        if (current.ProxyEnabled && current.ProxyServer.Length > 0) return SystemProxyConflictKind.ExistingProxy;
        if (current.AutoConfigUrl.Length > 0) return SystemProxyConflictKind.AutoConfigScript;
        if (current.AutoDetect) return SystemProxyConflictKind.AutoDetect;
        return SystemProxyConflictKind.None;
    }

    private static string ConflictMessage(SystemProxyConflictKind kind) => kind switch
    {
        SystemProxyConflictKind.ExistingProxy => "既に別のプロキシが設定されています。",
        SystemProxyConflictKind.AutoConfigScript => "自動構成スクリプト（PAC）が設定されています。",
        SystemProxyConflictKind.AutoDetect => "プロキシの自動検出が有効です。",
        SystemProxyConflictKind.OrganizationPolicy => "プロキシ設定が組織のポリシーで管理されています。",
        _ => "プロキシ設定に競合があります。",
    };
}
