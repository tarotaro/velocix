namespace MultiLAN.SystemProxy;

/// <summary>A point-in-time view of everything the GUI/CLI needs to render the system-proxy state.</summary>
/// <param name="Current">The six managed WinINET values right now (presence included).</param>
/// <param name="Policy">Organization-policy scan result.</param>
/// <param name="Conflict">The conflict that blocks applying, or <see cref="SystemProxyConflict.None"/>.</param>
/// <param name="Backup">The persisted pre-change backup, or null when none exists / none is readable.</param>
/// <param name="ReadError">Set when the registry could not be read at all (GUI shows this instead of values).</param>
public sealed record SystemProxyStatus(
    WinINETProxySnapshot Current,
    OrganizationPolicyState Policy,
    SystemProxyConflict Conflict,
    SystemProxyBackup? Backup,
    string? ReadError = null)
{
    /// <summary>
    /// True when VELOCIX's proxy is currently applied: a backup exists AND the live WinINET
    /// values still point at the applied server. The backup is the source of truth for
    /// "we changed this" — without it there is nothing to restore and nothing to claim.
    /// </summary>
    public bool IsApplied => Backup is not null && Current.MatchesAppliedServer(Backup.AppliedServer);

    /// <summary>
    /// True when a backup exists but the live values no longer match the applied server —
    /// the settings were changed outside VELOCIX since it applied. Auto-restore must NOT
    /// overwrite that; the user can still restore the original explicitly.
    /// </summary>
    public bool HasMismatchedBackup => Backup is not null && !Current.MatchesAppliedServer(Backup.AppliedServer);
}

/// <summary>Result of <see cref="SystemProxyManager.Apply"/>.</summary>
public enum SystemProxyApplyOutcome
{
    /// <summary>The proxy was applied and verified; the backup is persisted.</summary>
    Applied,

    /// <summary>An existing proxy / PAC / auto-detect / organization policy blocks applying. Nothing was changed.</summary>
    Conflict,

    /// <summary>
    /// A backup from an earlier session is pending. VELOCIX refuses to apply on top of it
    /// (that would lose the true original settings); restore first.
    /// </summary>
    PendingRestore,

    /// <summary>The operation failed (registry error, verify mismatch, ...). See <see cref="Message"/>.</summary>
    Failed,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Conflict">Set when <see cref="Outcome"/> is <see cref="SystemProxyApplyOutcome.Conflict"/>.</param>
/// <param name="AppliedServer">The applied server string on success (e.g. "127.0.0.1:18080").</param>
/// <param name="Message">Failure reason (credential-masked), or null on success/conflict.</param>
public sealed record SystemProxyApplyResult(
    SystemProxyApplyOutcome Outcome,
    SystemProxyConflict? Conflict = null,
    string? AppliedServer = null,
    string? Message = null)
{
    public bool IsSuccess => Outcome == SystemProxyApplyOutcome.Applied;
}

/// <summary>Result of <see cref="SystemProxyManager.Restore"/>.</summary>
public enum SystemProxyRestoreOutcome
{
    /// <summary>The original settings were restored, verified, and the backup deleted.</summary>
    Restored,

    /// <summary>No backup exists — nothing to do (idempotent no-op).</summary>
    NothingToRestore,

    /// <summary>
    /// Restore failed (registry error or verify mismatch). The backup is KEPT for retry and
    /// no further values are written — the user's current settings are never overwritten.
    /// </summary>
    Failed,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Message">Failure reason (credential-masked), or null on success.</param>
public sealed record SystemProxyRestoreResult(SystemProxyRestoreOutcome Outcome, string? Message = null)
{
    /// <summary>True when no user action is needed (restored, or nothing to restore).</summary>
    public bool IsSuccess => Outcome is SystemProxyRestoreOutcome.Restored or SystemProxyRestoreOutcome.NothingToRestore;
}

/// <summary>
/// Orchestrates the one-click system-proxy flow (VELO-54, docs/adr/0014): conflict check →
/// persist backup → apply → verify → broadcast; and restore → verify → delete backup.
///
/// Safety rules encoded here (all unit-tested):
/// <list type="bullet">
///   <item>Never overwrite an existing proxy / PAC / auto-detect / organization policy —
///   applying stops with a <see cref="SystemProxyApplyOutcome.Conflict"/> before any write.</item>
///   <item>Never apply while a previous session's backup is pending — that would lose the
///   true original settings (<see cref="SystemProxyApplyOutcome.PendingRestore"/>).</item>
///   <item>The backup is persisted BEFORE the registry is touched and deleted only after a
///   verified restore; an apply failure rolls back and keeps the backup when even the
///   rollback cannot be verified.</item>
///   <item>Restore failure keeps the backup and writes nothing else (retry is always safe).</item>
///   <item>Logs and messages mask credentials (ProxyServer userinfo); the backup file keeps
///   the raw value because restore must reproduce it exactly.</item>
/// </list>
///
/// The manager is synchronous: every operation is a few registry writes plus a broadcast.
/// It never throws for expected failures (registry access denied, verify mismatch, ...) —
/// those come back as results. Unexpected bugs are converted to <see cref="Failed"/> results
/// too, so a GUI button can never crash the app on a settings problem.
/// </summary>
public sealed class SystemProxyManager
{
    private readonly IWinINETProxyStore _store;
    private readonly SystemProxyPaths _paths;

    public SystemProxyManager(IWinINETProxyStore store, SystemProxyPaths? paths = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _paths = paths ?? SystemProxyPaths.Default;
    }

    /// <summary>The file locations this manager uses (GUI log viewer / CLI diagnostics).</summary>
    public SystemProxyPaths Paths => _paths;

    /// <summary>
    /// Reads the full current state. Never throws: a registry read failure comes back as a
    /// status with <see cref="SystemProxyStatus.ReadError"/> set and empty values.
    /// </summary>
    public SystemProxyStatus GetStatus()
    {
        try
        {
            WinINETProxySnapshot current = _store.ReadCurrent();
            OrganizationPolicyState policy = _store.ReadOrganizationPolicy();
            SystemProxyConflict conflict = SystemProxyConflictDetector.Detect(current, policy);
            SystemProxyBackup? backup = SystemProxyBackup.TryLoad(_paths.BackupFile);

            // VELOCIX's OWN applied proxy is not a conflict: while the backup proves we set
            // the current values, suppress the detector's ExistingProxy verdict so the GUI
            // and diagnostics show "applied", not "an existing proxy blocks us".
            if (backup is not null && current.MatchesAppliedServer(backup.AppliedServer))
                conflict = SystemProxyConflict.None;

            return new SystemProxyStatus(current, policy, conflict, backup);
        }
        catch (Exception ex)
        {
            return new SystemProxyStatus(
                WinINETProxySnapshot.Empty,
                OrganizationPolicyState.Unknown,
                SystemProxyConflict.None,
                Backup: null,
                ReadError: ex.Message);
        }
    }

    /// <summary>
    /// Applies the VELOCIX loopback proxy as the Windows user proxy on <paramref name="port"/>.
    /// Order: pending-backup guard (idempotent success when already applied, refuse when a
    /// mismatched backup is pending) → conflict check → persist backup → write → verify →
    /// broadcast. On any failure after the backup is persisted, the original settings are
    /// restored (and the backup kept when even that cannot be verified).
    /// </summary>
    public SystemProxyApplyResult Apply(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be 1..65535.");

        try
        {
            WinINETProxySnapshot current = _store.ReadCurrent();

            // The pending-backup guard runs BEFORE conflict detection: while a backup exists,
            // the only safe move is to restore the original settings — applying on top would
            // overwrite the backup and lose the true original values. (Conflict detection
            // would otherwise misreport VELOCIX's own applied proxy as an "existing proxy".)
            SystemProxyBackup? pending = SystemProxyBackup.TryLoad(_paths.BackupFile);
            if (pending is not null)
            {
                if (current.MatchesAppliedServer(pending.AppliedServer))
                {
                    // Already applied by an earlier run of this flow: idempotent success,
                    // nothing is written and the backup is kept untouched.
                    Log("apply-already-applied", "port=" + port);
                    return new SystemProxyApplyResult(SystemProxyApplyOutcome.Applied, AppliedServer: pending.AppliedServer);
                }

                Log("apply-pending-restore");
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.PendingRestore);
            }

            OrganizationPolicyState policy = _store.ReadOrganizationPolicy();
            SystemProxyConflict conflict = SystemProxyConflictDetector.Detect(current, policy);
            if (conflict.Kind != SystemProxyConflictKind.None)
            {
                Log("apply-conflict", "kind=" + conflict.Kind, "detail=" + conflict.Detail);
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Conflict, Conflict: conflict);
            }

            string server = SystemProxyText.BuildServerString(port);
            var backup = new SystemProxyBackup
            {
                CreatedAtUtc = DateTimeOffset.UtcNow,
                AppliedPort = port,
                AppliedServer = server,
                Original = current,
            };

            try
            {
                backup.Save(_paths.BackupFile);
            }
            catch (Exception ex)
            {
                Log("apply-backup-failed", "error=" + ex.Message);
                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
                    Message: $"the backup of your current proxy settings could not be saved ({ex.Message}); nothing was changed");
            }

            WinINETProxySnapshot target = BuildAppliedSnapshot(current, server);
            bool applied = TryApplyAndVerify(target, server, out string? failure);
            if (!applied)
            {
                bool rolledBack = TryRollback(current);
                if (rolledBack)
                {
                    SystemProxyBackup.Delete(_paths.BackupFile);
                    Log("apply-failed-rolled-back", "error=" + failure);
                }
                else
                {
                    // Keep the backup file: it is the recovery path for a partially written state.
                    Log("apply-failed-backup-kept", "error=" + failure);
                    return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed,
                        Message: $"{failure}; your original settings could not be fully restored automatically — " +
                                 "a backup was kept, use 'Restore original settings' to recover");
                }

                return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed, Message: failure);
            }

            _store.NotifySettingsChanged();
            Log("applied", "port=" + port, "server=" + (SystemProxyText.MaskProxyServer(server) ?? ""));
            return new SystemProxyApplyResult(SystemProxyApplyOutcome.Applied, AppliedServer: server);
        }
        catch (Exception ex)
        {
            Log("apply-error", "error=" + ex.Message);
            return new SystemProxyApplyResult(SystemProxyApplyOutcome.Failed, Message: ex.Message);
        }
    }

    /// <summary>
    /// Restores the settings saved in the backup, verifies the read-back matches the original
    /// EXACTLY (presence included), then deletes the backup. Idempotent: with no backup this
    /// is a no-op. On failure the backup is kept and nothing else is written.
    /// </summary>
    public SystemProxyRestoreResult Restore()
    {
        try
        {
            SystemProxyBackup? backup = SystemProxyBackup.TryLoad(_paths.BackupFile);
            if (backup is null)
            {
                if (File.Exists(_paths.BackupFile))
                {
                    // The file exists but is unreadable/corrupt — deleting or ignoring it would
                    // lose the only record of the original settings. Report instead.
                    Log("restore-failed", "error=backup file exists but could not be read");
                    return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed,
                        "the backup file exists but could not be read; it was not modified");
                }

                Log("restore-noop", "no backup present");
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.NothingToRestore);
            }

            WinINETProxySnapshot original = backup.Original;
            try
            {
                _store.ApplyCurrent(original);
            }
            catch (Exception ex)
            {
                Log("restore-failed", "error=" + ex.Message);
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed,
                    $"your proxy settings could not be restored ({ex.Message}); the backup was kept — please retry");
            }

            WinINETProxySnapshot readBack = _store.ReadCurrent();
            if (!readBack.DeepEquals(original))
            {
                // Verify mismatch (e.g. a policy interferes with the write): keep the backup,
                // write nothing else, and let the user retry. Never claim success.
                Log("restore-verify-failed", "expected=" + original + " actual=" + readBack);
                return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed,
                    "the restored settings could not be verified; the backup was kept and your current settings were not overwritten — please retry");
            }

            SystemProxyBackup.Delete(_paths.BackupFile);
            _store.NotifySettingsChanged();
            Log("restored", "port=" + backup.AppliedPort,
                "server=" + (SystemProxyText.MaskProxyServer(backup.AppliedServer) ?? ""));
            return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Restored);
        }
        catch (Exception ex)
        {
            Log("restore-error", "error=" + ex.Message);
            return new SystemProxyRestoreResult(SystemProxyRestoreOutcome.Failed, ex.Message);
        }
    }

    // ---- internals -----------------------------------------------------------------------

    private WinINETProxySnapshot BuildAppliedSnapshot(WinINETProxySnapshot current, string server) => new()
    {
        ProxyEnable = 1,
        ProxyEnablePresent = true,
        ProxyServer = server,
        // Everything else stays exactly as the user had it (the conflict check guarantees
        // AutoDetect/PAC are clean; the user's bypass list and legacy value are preserved).
        ProxyLegacy = current.ProxyLegacy,
        ProxyOverride = current.ProxyOverride,
        AutoConfigURL = current.AutoConfigURL,
        AutoDetect = current.AutoDetect,
        AutoDetectPresent = current.AutoDetectPresent,
    };

    private bool TryApplyAndVerify(WinINETProxySnapshot target, string server, out string? failure)
    {
        failure = null;
        try
        {
            _store.ApplyCurrent(target);
        }
        catch (Exception ex)
        {
            failure = $"the proxy settings could not be written ({ex.Message})";
            return false;
        }

        try
        {
            WinINETProxySnapshot readBack = _store.ReadCurrent();
            if (!readBack.MatchesAppliedServer(server) || readBack.ProxyEnable != 1)
            {
                failure = "the written proxy settings could not be verified";
                return false;
            }
        }
        catch (Exception ex)
        {
            failure = $"the written proxy settings could not be verified ({ex.Message})";
            return false;
        }

        return true;
    }

    /// <summary>Best-effort rollback to <paramref name="original"/>; true when verified.</summary>
    private bool TryRollback(WinINETProxySnapshot original)
    {
        try
        {
            _store.ApplyCurrent(original);
            return _store.ReadCurrent().DeepEquals(original);
        }
        catch (Exception ex)
        {
            Log("rollback-failed", "error=" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Appends one state-transition line to the per-user log. Logging failures are swallowed
    /// (a broken log must never break a settings operation). Values passed here are already
    /// credential-masked by the callers.
    /// </summary>
    private void Log(string action, params string[] fields)
    {
        try
        {
            Directory.CreateDirectory(_paths.LogDirectory);
            string line = string.Join(" | ",
                new[] { DateTimeOffset.UtcNow.ToString("O"), action }.Concat(fields));
            File.AppendAllText(_paths.LogFile, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostics only — never fatal.
        }
    }
}