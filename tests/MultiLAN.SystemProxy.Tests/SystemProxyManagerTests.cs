using MultiLAN.SystemProxy;
using Xunit;

namespace MultiLAN.SystemProxy.Tests;

/// <summary>
/// VELO-54 apply/restore orchestration against the in-memory store: every safety rule of
/// docs/adr/0014 — conflict stops before any write, pending backups are never overwritten,
/// failures roll back and keep the backup, restore is presence-exact and verified, logs
/// never contain credentials.
/// </summary>
public sealed class SystemProxyManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "velocix-manager-tests-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryWinINETProxyStore _store = new();
    private readonly SystemProxyManager _manager;

    public SystemProxyManagerTests()
    {
        Directory.CreateDirectory(_dir);
        _manager = new SystemProxyManager(_store, new SystemProxyPaths(_dir));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string BackupPath => Path.Combine(_dir, SystemProxyPaths.BackupFileName);

    /// <summary>The clean Windows 11 baseline: ProxyEnable=0 present, ProxyOverride=*.local, rest absent.</summary>
    private InMemoryWinINETProxyStore SeedBaseline()
        => _store.WithValues(proxyEnable: 0, proxyOverride: "*.local");

    // ---- Apply: happy path ----------------------------------------------------------------

    [Fact]
    public void Apply_CleanBaseline_AppliesVerifiesAndPersistsBackup()
    {
        SeedBaseline();

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.True(result.IsSuccess);
        Assert.Equal("127.0.0.1:18080", result.AppliedServer);

        // Registry state: proxy on, our server, the user's bypass list preserved.
        Assert.Equal(1, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
        Assert.Equal("127.0.0.1:18080", _store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
        Assert.Equal("*.local", _store.ReadRawString(WinINETProxySnapshot.ProxyOverrideValueName));

        // Backup persisted with the exact original (ProxyServer absent!).
        SystemProxyBackup? backup = SystemProxyBackup.TryLoad(BackupPath);
        Assert.NotNull(backup);
        Assert.Equal(18080, backup!.AppliedPort);
        Assert.Null(backup.Original.ProxyServer);
        Assert.True(backup.Original.ProxyEnablePresent);
        Assert.Equal(0, backup.Original.ProxyEnable);

        // Status reports applied (our own proxy is suppressed from the conflict verdict);
        // broadcast happened.
        SystemProxyStatus status = _manager.GetStatus();
        Assert.True(status.IsApplied);
        Assert.Equal(SystemProxyConflictKind.None, status.Conflict.Kind);
        Assert.Equal(1, _store.NotifyCount);
    }

    [Fact]
    public void Apply_AppliedState_SurvivesStatusQueries()
    {
        SeedBaseline();
        _manager.Apply(18080);

        // Re-reading status repeatedly must not mutate anything.
        SystemProxyStatus s1 = _manager.GetStatus();
        SystemProxyStatus s2 = _manager.GetStatus();
        Assert.True(s1.IsApplied && s2.IsApplied);
        Assert.Equal(1, _store.NotifyCount); // no extra broadcasts from reads
    }

    [Fact]
    public void Apply_NonDefaultPort_UsesThatPort()
    {
        SeedBaseline();
        SystemProxyApplyResult result = _manager.Apply(28080);
        Assert.True(result.IsSuccess);
        Assert.Equal("127.0.0.1:28080", _store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
    }

    // ---- Apply: conflict stops before any write -------------------------------------------

    [Fact]
    public void Apply_ExistingProxy_StopsAsConflict_ChangesNothing()
    {
        _store.WithValues(proxyEnable: 1, proxyServer: "proxy.corp:8080", proxyOverride: "*.local");

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.Conflict, result.Outcome);
        Assert.Equal(SystemProxyConflictKind.ExistingProxy, result.Conflict!.Kind);
        Assert.Equal(1, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
        Assert.Equal("proxy.corp:8080", _store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
        Assert.False(File.Exists(BackupPath));           // no backup written
        Assert.Equal(0, _store.NotifyCount);              // no broadcast
    }

    [Fact]
    public void Apply_PacScript_StopsAsConflict()
    {
        _store.WithValues(proxyEnable: 0, autoConfigUrl: "http://pac.corp/script.pac");
        Assert.Equal(SystemProxyConflictKind.PacScript, _manager.Apply(18080).Conflict!.Kind);
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Apply_AutoDetectOn_StopsAsConflict()
    {
        _store.WithValues(proxyEnable: 0, autoDetect: 1);
        Assert.Equal(SystemProxyConflictKind.AutoDetectEnabled, _manager.Apply(18080).Conflict!.Kind);
    }

    [Fact]
    public void Apply_OrganizationPolicy_StopsAsConflict()
    {
        SeedBaseline();
        _store.WithPolicyValue("machine", "ProxyServer");

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.Conflict, result.Outcome);
        Assert.Equal(SystemProxyConflictKind.OrganizationPolicy, result.Conflict!.Kind);
        Assert.False(File.Exists(BackupPath));
    }

    // ---- Apply: pending-backup guard -------------------------------------------------------

    [Fact]
    public void Apply_AlreadyApplied_IsIdempotent_NothingRewritten()
    {
        SeedBaseline();
        _manager.Apply(18080);
        SystemProxyBackup? first = SystemProxyBackup.TryLoad(BackupPath);
        Assert.NotNull(first);

        // Applying again while our own proxy is applied: idempotent success, no new writes.
        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.True(result.IsSuccess);
        Assert.Equal("127.0.0.1:18080", result.AppliedServer);
        Assert.Equal(1, _store.NotifyCount); // no extra broadcast from the no-op
        SystemProxyBackup? second = SystemProxyBackup.TryLoad(BackupPath);
        Assert.True(first!.Original.DeepEquals(second!.Original));
        Assert.Equal(first.CreatedAtUtc, second.CreatedAtUtc); // backup untouched
    }

    [Fact]
    public void Apply_MismatchedBackup_RefusesWithPendingRestore_ValuesUntouched()
    {
        SeedBaseline();
        _manager.Apply(18080);
        // The user changes the proxy themselves while VELOCIX is dead (backup no longer
        // matches the live values): applying must refuse — never overwrite the backup.
        _store.WithValues(proxyEnable: 1, proxyServer: "my-own-proxy:3128", proxyOverride: "*.local");

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.PendingRestore, result.Outcome);
        Assert.Equal("my-own-proxy:3128", _store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
        Assert.Equal(1, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
    }

    // ---- Apply: failure handling ------------------------------------------------------------

    [Fact]
    public void Apply_StoreFailure_RollsBack_KeepsNothing()
    {
        SeedBaseline();
        _store.FailNextApply = true;

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.Failed, result.Outcome);
        Assert.Contains("could not be written", result.Message);
        // Rolled back to the baseline exactly.
        Assert.Equal(0, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
        Assert.False(_store.IsValuePresent(WinINETProxySnapshot.ProxyServerValueName));
        Assert.Equal("*.local", _store.ReadRawString(WinINETProxySnapshot.ProxyOverrideValueName));
        // Backup removed because the rollback was verified.
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Apply_VerifyMismatch_RollsBackAndReports()
    {
        SeedBaseline();
        _store.CorruptProxyServerOnApply = "wrong:1";

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.Failed, result.Outcome);
        Assert.Contains("could not be verified", result.Message);
        // The corrupted write was rolled back to the baseline.
        Assert.False(_store.IsValuePresent(WinINETProxySnapshot.ProxyServerValueName));
        Assert.Equal(0, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Apply_RollbackAlsoFails_KeepsBackupForRecovery()
    {
        SeedBaseline();
        // Every ApplyCurrent throws: the apply fails AND the rollback cannot restore the
        // original, so the persisted backup is the only remaining recovery path.
        var faulty = new FaultyApplyStore(_store);
        var manager = new SystemProxyManager(faulty, new SystemProxyPaths(_dir));

        SystemProxyApplyResult result = manager.Apply(18080);

        Assert.Equal(SystemProxyApplyOutcome.Failed, result.Outcome);
        // The backup file is KEPT — it is the only recovery path for a partial state.
        Assert.True(File.Exists(BackupPath));
        Assert.Contains("backup was kept", result.Message);
    }

    /// <summary>Makes EVERY ApplyCurrent throw (apply failure + rollback failure).</summary>
    private sealed class FaultyApplyStore : IWinINETProxyStore
    {
        private readonly InMemoryWinINETProxyStore _inner;
        private int _applyCalls;

        public FaultyApplyStore(InMemoryWinINETProxyStore inner) => _inner = inner;

        public WinINETProxySnapshot ReadCurrent() => _inner.ReadCurrent();
        public OrganizationPolicyState ReadOrganizationPolicy() => _inner.ReadOrganizationPolicy();
        public void NotifySettingsChanged() => _inner.NotifySettingsChanged();

        public void ApplyCurrent(WinINETProxySnapshot target)
        {
            _applyCalls++;
            throw new UnauthorizedAccessException($"injected failure #{_applyCalls}");
        }
    }

    // ---- Restore ---------------------------------------------------------------------------

    [Fact]
    public void Restore_Applied_RestoresOriginalExactly_AndDeletesBackup()
    {
        SeedBaseline();
        _manager.Apply(18080);

        SystemProxyRestoreResult result = _manager.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Restored, result.Outcome);
        // Exact original state, presence included.
        Assert.Equal(0, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
        Assert.False(_store.IsValuePresent(WinINETProxySnapshot.ProxyServerValueName)); // absent again!
        Assert.Equal("*.local", _store.ReadRawString(WinINETProxySnapshot.ProxyOverrideValueName));
        Assert.False(File.Exists(BackupPath));

        SystemProxyStatus status = _manager.GetStatus();
        Assert.False(status.IsApplied);
        Assert.Null(status.Backup);
        Assert.Equal(2, _store.NotifyCount); // one broadcast per apply + restore
    }

    [Fact]
    public void Restore_RestoresPerProtocolProxyServer_Verbatim()
    {
        _store.WithValues(
            proxyEnable: 0,
            proxyServer: "http=proxy.corp:8080;https=proxy.corp:8443;socks=socks.corp:1080",
            proxyOverride: "<local>");

        _manager.Apply(18080);
        _manager.Restore();

        Assert.Equal("http=proxy.corp:8080;https=proxy.corp:8443;socks=socks.corp:1080",
            _store.ReadRawString(WinINETProxySnapshot.ProxyServerValueName));
        Assert.Equal(0, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
    }

    [Fact]
    public void Restore_NoBackup_IsIdempotentNoOp()
    {
        SeedBaseline();
        SystemProxyRestoreResult result = _manager.Restore();
        Assert.Equal(SystemProxyRestoreOutcome.NothingToRestore, result.Outcome);
        Assert.True(result.IsSuccess);
        Assert.Equal(0, _store.ReadRawInt(WinINETProxySnapshot.ProxyEnableValueName));
    }

    [Fact]
    public void Restore_CorruptBackupFile_Fails_WithoutDeleting()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(BackupPath, "not json at all");

        SystemProxyRestoreResult result = _manager.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Failed, result.Outcome);
        Assert.True(File.Exists(BackupPath)); // the only record — never destroyed
    }

    [Fact]
    public void Restore_StoreFailure_KeepsBackup_ForRetry()
    {
        SeedBaseline();
        _manager.Apply(18080);
        _store.FailNextApply = true;

        SystemProxyRestoreResult result = _manager.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Failed, result.Outcome);
        Assert.Contains("retry", result.Message);
        Assert.True(File.Exists(BackupPath)); // retry must stay possible

        // A retry after the fault clears succeeds.
        SystemProxyRestoreResult retry = _manager.Restore();
        Assert.Equal(SystemProxyRestoreOutcome.Restored, retry.Outcome);
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Restore_VerifyMismatch_KeepsBackup_AndWritesNothingElse()
    {
        SeedBaseline();
        // Simulate a policy that rewrites ProxyOverride on every write: apply only verifies
        // the server/enable (which survive), restore verifies EVERY value and must fail.
        var corrupting = new CorruptingStore(_store);
        var manager = new SystemProxyManager(corrupting, new SystemProxyPaths(_dir));
        manager.Apply(18080);

        SystemProxyRestoreResult result = manager.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Failed, result.Outcome);
        Assert.Contains("could not be verified", result.Message);
        Assert.True(File.Exists(BackupPath)); // backup kept — retry must stay possible
    }

    /// <summary>Makes every write store a ProxyOverride the original never had.</summary>
    private sealed class CorruptingStore : IWinINETProxyStore
    {
        private readonly InMemoryWinINETProxyStore _inner;
        public CorruptingStore(InMemoryWinINETProxyStore inner) => _inner = inner;
        public WinINETProxySnapshot ReadCurrent() => _inner.ReadCurrent();
        public OrganizationPolicyState ReadOrganizationPolicy() => _inner.ReadOrganizationPolicy();
        public void NotifySettingsChanged() => _inner.NotifySettingsChanged();
        public void ApplyCurrent(WinINETProxySnapshot target)
        {
            _inner.ApplyCurrent(target);
            _inner.WithValues(proxyOverride: "corrupted-by-policy");
        }
    }

    // ---- Orphan / startup recovery ----------------------------------------------------------

    [Fact]
    public void StartupOrphan_BackupPresentAndStillApplied_DetectedForAutoRestore()
    {
        SeedBaseline();
        _manager.Apply(18080);
        // Simulate "GUI crashed": a NEW manager instance over the same store/paths finds the
        // backup and the applied state — the startup check must offer auto-restore.
        var restart = new SystemProxyManager(_store, new SystemProxyPaths(_dir));
        SystemProxyStatus status = restart.GetStatus();

        Assert.NotNull(status.Backup);
        Assert.True(status.IsApplied);
        Assert.False(status.HasMismatchedBackup);

        // Auto-restore then works and clears everything.
        Assert.Equal(SystemProxyRestoreOutcome.Restored, restart.Restore().Outcome);
        Assert.False(restart.GetStatus().IsApplied);
    }

    [Fact]
    public void StartupOrphan_SettingsChangedOutside_Mismatched_NotAutoRestored()
    {
        SeedBaseline();
        _manager.Apply(18080);
        // The user changed the proxy themselves while VELOCIX was dead.
        _store.WithValues(proxyEnable: 1, proxyServer: "my-own-proxy:3128");

        var restart = new SystemProxyManager(_store, new SystemProxyPaths(_dir));
        SystemProxyStatus status = restart.GetStatus();

        Assert.NotNull(status.Backup);
        Assert.False(status.IsApplied);
        Assert.True(status.HasMismatchedBackup); // GUI must NOT overwrite; offers manual restore
    }

    // ---- Logging ----------------------------------------------------------------------------

    [Fact]
    public void Log_RecordsTransitions_AndNeverCredentials()
    {
        // A DISABLED proxy server carrying credentials: not a conflict, so the apply
        // proceeds — the log must still never contain the original value's credentials.
        _store.WithValues(
            proxyEnable: 0,
            proxyServer: "user:sup3rs3cret@proxy.corp:8080",
            proxyOverride: "*.local");

        _manager.Apply(18080);
        _manager.Restore();

        string log = File.ReadAllText(new SystemProxyPaths(_dir).LogFile);
        Assert.Contains("applied", log);
        Assert.Contains("restored", log);
        Assert.DoesNotContain("sup3rs3cret", log);
    }

    [Fact]
    public void Log_ConflictDetail_MasksCredentials()
    {
        _store.WithValues(proxyEnable: 1, proxyServer: "user:sup3rs3cret@proxy.corp:8080");
        _manager.Apply(18080);

        string log = File.ReadAllText(new SystemProxyPaths(_dir).LogFile);
        Assert.Contains("apply-conflict", log);
        Assert.DoesNotContain("sup3rs3cret", log);
    }

    [Fact]
    public void Log_UnwritableDirectory_NeverBreaksOperations()
    {
        // Point the log at a path that cannot be created (a file where a directory must be).
        string blocker = Path.Combine(_dir, "logs");
        File.WriteAllText(blocker, "I am a file, not a directory");
        SeedBaseline();

        SystemProxyApplyResult result = _manager.Apply(18080);

        Assert.True(result.IsSuccess); // logging failure is swallowed, the operation succeeds
    }

    // ---- Status ------------------------------------------------------------------------------

    [Fact]
    public void GetStatus_StoreFailure_ReturnsReadError_InsteadOfThrowing()
    {
        var broken = new BrokenReadStore();
        var manager = new SystemProxyManager(broken, new SystemProxyPaths(_dir));

        SystemProxyStatus status = manager.GetStatus();

        Assert.NotNull(status.ReadError);
        Assert.Equal(SystemProxyConflictKind.None, status.Conflict.Kind);
    }

    private sealed class BrokenReadStore : IWinINETProxyStore
    {
        public WinINETProxySnapshot ReadCurrent() => throw new UnauthorizedAccessException("registry denied");
        public OrganizationPolicyState ReadOrganizationPolicy() => OrganizationPolicyState.Unknown;
        public void ApplyCurrent(WinINETProxySnapshot target) { }
        public void NotifySettingsChanged() { }
    }
}