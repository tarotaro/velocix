namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>Why VELOCIX will not take over the WinINET proxy without the user resolving it first (VELO-54).</summary>
public enum SystemProxyConflictKind
{
    /// <summary>No conflict.</summary>
    None = 0,

    /// <summary>A manual proxy server not set by VELOCIX is already configured.</summary>
    ExistingProxy,

    /// <summary>A PAC (auto-config) script URL is configured.</summary>
    AutoConfigScript,

    /// <summary>WPAD auto-detect is enabled.</summary>
    AutoDetect,

    /// <summary>An administrator / group policy owns the proxy configuration.</summary>
    OrganizationPolicy,
}

/// <summary>The outcome category of <see cref="SystemProxyManager.Apply"/>.</summary>
public enum SystemProxyApplyOutcome
{
    /// <summary>The original was backed up and the VELOCIX proxy is now the per-user WinINET proxy.</summary>
    Applied,

    /// <summary>VELOCIX was already applied with the same endpoint; nothing changed (idempotent).</summary>
    AlreadyApplied,

    /// <summary>The user did not confirm; nothing was read or changed.</summary>
    ConsentRequired,

    /// <summary>A pre-existing proxy / PAC / auto-detect / policy was found; nothing changed.</summary>
    Conflict,

    /// <summary>WinINET proxy changes are not available here (non-Windows, or no user context); nothing changed.</summary>
    Unavailable,

    /// <summary>The change could not be completed; the manager rolled back to leave the original intact.</summary>
    Failed,

    /// <summary>
    /// The write returned success but a re-read did not confirm the VELOCIX proxy actually took
    /// effect (e.g. a policy or the OS silently refused it). The backup is kept so the user can
    /// restore, and the GUI reports the live configuration rather than claiming success.
    /// </summary>
    VerifyFailed,
}

/// <summary>The outcome category of <see cref="SystemProxyManager.Restore"/>.</summary>
public enum SystemProxyRestoreOutcome
{
    /// <summary>The original configuration was written back and verified to match exactly; the backup was cleared.</summary>
    Restored,

    /// <summary>There was nothing to restore (VELOCIX was not managing the proxy); idempotent success.</summary>
    NothingToRestore,

    /// <summary>
    /// The restore could not be verified: the write did not reproduce the original exactly, or
    /// the verifying re-read itself failed (the write landed, but its effect is unconfirmed —
    /// VELO-291 review P2-1). The backup is kept for a retry and the live configuration is NOT
    /// overwritten further.
    /// </summary>
    VerifyFailed,

    /// <summary>WinINET proxy changes are not available here; the backup is kept.</summary>
    Unavailable,

    /// <summary>The restore write threw; the backup is kept for a retry.</summary>
    Failed,
}

/// <summary>Result of <see cref="SystemProxyManager.Apply"/>. Never throws; failures are reported here.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Conflict">The conflict kind when <paramref name="Outcome"/> is <see cref="SystemProxyApplyOutcome.Conflict"/>.</param>
/// <param name="Current">The live configuration observed (for conflict display); null when not read.</param>
/// <param name="Applied">The configuration VELOCIX set on success; null otherwise.</param>
/// <param name="Message">A credential-free, Japanese-ready human explanation.</param>
public sealed record SystemProxyApplyResult(
    SystemProxyApplyOutcome Outcome,
    SystemProxyConflictKind Conflict,
    WinInetProxySettings? Current,
    WinInetProxySettings? Applied,
    string Message)
{
    public bool Succeeded => Outcome is SystemProxyApplyOutcome.Applied or SystemProxyApplyOutcome.AlreadyApplied;

    /// <summary>True when the apply did not verifiably take effect and the GUI should offer a stop/restore + retry.</summary>
    public bool NeedsRetry => Outcome is SystemProxyApplyOutcome.VerifyFailed;
}

/// <summary>Result of <see cref="SystemProxyManager.Restore"/>. Never throws; failures are reported here.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Restored">The configuration written back on success; null otherwise.</param>
/// <param name="Current">The live configuration after a failed verify (what the user is left with); null otherwise.</param>
/// <param name="Message">A credential-free, Japanese-ready human explanation.</param>
public sealed record SystemProxyRestoreResult(
    SystemProxyRestoreOutcome Outcome,
    WinInetProxySettings? Restored,
    WinInetProxySettings? Current,
    string Message)
{
    public bool Succeeded => Outcome is SystemProxyRestoreOutcome.Restored or SystemProxyRestoreOutcome.NothingToRestore;

    /// <summary>True when the restore failed and the GUI should show a warning + retry (never overwriting current).</summary>
    public bool NeedsRetry => Outcome is SystemProxyRestoreOutcome.VerifyFailed or SystemProxyRestoreOutcome.Failed;
}

/// <summary>A read-only snapshot of where the system-proxy integration currently stands (for the GUI / tray / logs).</summary>
/// <param name="Available">WinINET proxy changes are possible here.</param>
/// <param name="ManagedByVelocix">VELOCIX currently owns the WinINET proxy (a backup exists).</param>
/// <param name="AppliedProxyServer">The proxy server VELOCIX applied; empty when not managed.</param>
/// <param name="Drifted">VELOCIX is managing, but the live proxy no longer matches what VELOCIX applied (something else changed it).</param>
/// <param name="Current">The live WinINET configuration; null when unavailable or not read.</param>
/// <param name="BackupCapturedAt">When the original was captured; null when not managed.</param>
public sealed record SystemProxyStatus(
    bool Available,
    bool ManagedByVelocix,
    string AppliedProxyServer,
    bool Drifted,
    WinInetProxySettings? Current,
    DateTimeOffset? BackupCapturedAt);
