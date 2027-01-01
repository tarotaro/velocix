using MultiLAN.Core.Net.Proxy.SystemProxy;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Behaviour of the VELO-54 one-click browser-acceleration state machine
/// (<see cref="SystemProxyManager"/>): consent gating, back-up-before-change, conflict safety,
/// exact restore, idempotency and crash recovery — all against the in-memory WinINET store so
/// the logic is covered on any OS. The real Windows WinINET P/Invoke lives in the desktop
/// project and is verified separately on a real machine.
/// </summary>
public class SystemProxyManagerTests
{
    private const string VelocixProxy = "127.0.0.1:18080";

    private static (SystemProxyManager mgr, InMemorySystemProxyStore store) New(WinInetProxySettings? initial = null)
    {
        var store = new InMemorySystemProxyStore(initial);
        return (new SystemProxyManager(store, store), store);
    }

    // ---- consent / availability / policy -----------------------------------------------------

    [Fact]
    public void Apply_WithoutConsent_ChangesNothing()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New();

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: false);

        Assert.Equal(SystemProxyApplyOutcome.ConsentRequired, r.Outcome);
        Assert.Equal(0, store.WriteCount);
        Assert.Null(store.Load());
        Assert.Equal(WinInetProxySettings.Direct, store.Current);
    }

    [Fact]
    public void Apply_WhenUnavailable_ChangesNothing()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New();
        store.IsAvailable = false;

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Unavailable, r.Outcome);
        Assert.Equal(0, store.WriteCount);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Apply_WhenManagedByPolicy_ReportsConflictAndChangesNothing()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New();
        store.IsManagedByPolicy = true;

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Conflict, r.Outcome);
        Assert.Equal(SystemProxyConflictKind.OrganizationPolicy, r.Conflict);
        Assert.Equal(0, store.WriteCount);
        Assert.Null(store.Load());
    }

    // ---- apply on a clean system -------------------------------------------------------------

    [Fact]
    public void Apply_OnDirect_BacksUpOriginalThenSetsVelocixProxy()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Applied, r.Outcome);
        Assert.True(store.Current.ProxyEnabled);
        Assert.Equal(VelocixProxy, store.Current.ProxyServer);

        SystemProxyBackup? backup = store.Load();
        Assert.NotNull(backup);
        Assert.Equal(WinInetProxySettings.Direct, backup!.Original);
        Assert.Equal(VelocixProxy, backup.AppliedProxyServer);
    }

    [Fact]
    public void Apply_CapturesBackupBeforeWriting()
    {
        // The captured original must be the pre-change value, never the VELOCIX value.
        var original = new WinInetProxySettings { DirectConnection = true };
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(original);

        mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(original, store.Load()!.Original);
        Assert.NotEqual(store.Current, store.Load()!.Original);
    }

    // ---- conflict detection on first apply ---------------------------------------------------

    [Fact]
    public void Apply_WhenForeignProxySet_ReportsExistingProxyConflict()
    {
        var foreign = new WinInetProxySettings { ProxyEnabled = true, ProxyServer = "proxy.corp:8080", DirectConnection = false };
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(foreign);

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Conflict, r.Outcome);
        Assert.Equal(SystemProxyConflictKind.ExistingProxy, r.Conflict);
        Assert.Equal(foreign, store.Current);          // not overwritten
        Assert.Equal(foreign, r.Current);
        Assert.Equal(0, store.WriteCount);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Apply_WhenPacConfigured_ReportsAutoConfigConflict()
    {
        var pac = new WinInetProxySettings { AutoConfigUrl = "http://corp/proxy.pac", DirectConnection = false };
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(pac);

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyConflictKind.AutoConfigScript, r.Conflict);
        Assert.Equal(pac, store.Current);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Apply_WhenAutoDetectEnabled_ReportsAutoDetectConflict()
    {
        var wpad = new WinInetProxySettings { AutoDetect = true, DirectConnection = false };
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(wpad);

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyConflictKind.AutoDetect, r.Conflict);
        Assert.Null(store.Load());
    }

    // ---- idempotency / re-assert -------------------------------------------------------------

    [Fact]
    public void Apply_Twice_SameEndpoint_IsIdempotent()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);

        mgr.Apply(VelocixProxy, userConsent: true);
        int afterFirst = store.WriteCount;
        SystemProxyApplyResult second = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.AlreadyApplied, second.Outcome);
        Assert.Equal(afterFirst, store.WriteCount); // no second write
    }

    [Fact]
    public void Apply_WhileManaged_DifferentEndpoint_ReassertsAndKeepsOriginalBackup()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);

        SystemProxyApplyResult r = mgr.Apply("127.0.0.1:19090", userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Applied, r.Outcome);
        Assert.Equal("127.0.0.1:19090", store.Current.ProxyServer);
        SystemProxyBackup? backup = store.Load();
        Assert.Equal(WinInetProxySettings.Direct, backup!.Original);       // original preserved
        Assert.Equal("127.0.0.1:19090", backup.AppliedProxyServer);        // marker updated
    }

    [Fact]
    public void Apply_WriteFailure_RollsBackBackupAndLeavesOriginal()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        store.FailWrites = true;

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Failed, r.Outcome);
        Assert.Null(store.Load());                       // not managing (rolled back)
        Assert.Equal(WinInetProxySettings.Direct, store.Current);
    }

    // ---- restore -----------------------------------------------------------------------------

    [Fact]
    public void Restore_WhenNotManaged_IsNothingToRestore()
    {
        (SystemProxyManager mgr, _) = New();

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.NothingToRestore, r.Outcome);
        Assert.True(r.Succeeded);
    }

    [Fact]
    public void Restore_AfterApply_RestoresExactlyAndClearsBackup()
    {
        var original = new WinInetProxySettings { ProxyEnabled = false, DirectConnection = true, ProxyBypass = "<local>" };
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(original);
        mgr.Apply(VelocixProxy, userConsent: true);

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Restored, r.Outcome);
        Assert.Equal(original, store.Current);
        Assert.Null(store.Load());   // backup cleared only after a verified restore
    }

    [Fact]
    public void Restore_WhenWriteDoesNotTake_VerifyFailsKeepsBackupAndDoesNotOverwrite()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);

        // Simulate the OS silently refusing the restore write (sticks at the VELOCIX value).
        WinInetProxySettings stuck = store.Current;
        store.StickyValue = stuck;

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.VerifyFailed, r.Outcome);
        Assert.True(r.NeedsRetry);
        Assert.NotNull(store.Load());        // backup kept for the retry button
        Assert.Equal(stuck, store.Current);  // live config not overwritten further
    }

    [Fact]
    public void Restore_WhenVerifyReadFails_ReportsUnverifiedKeepsBackupAndNeverThrows()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);

        // VELO-291 review P2-1: the restore write lands, but the verifying re-read itself
        // fails (a transient Win32 / P/Invoke error). Restore must never throw, must not
        // claim a success it cannot confirm, and must keep the backup for a retry.
        store.FailReads = true;

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.VerifyFailed, r.Outcome);
        Assert.True(r.NeedsRetry);
        Assert.NotNull(store.Load());   // backup kept for the retry
        Assert.Null(r.Current);         // no confirmed live state to report
        Assert.Equal(WinInetProxySettings.Direct, r.Restored);  // what the retry will write
    }

    [Fact]
    public void Restore_RetryAfterVerifyReadFailure_Succeeds()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);
        store.FailReads = true;
        Assert.Equal(SystemProxyRestoreOutcome.VerifyFailed, mgr.Restore().Outcome);

        store.FailReads = false;
        SystemProxyRestoreResult retry = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Restored, retry.Outcome);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Restore_WriteFailure_KeepsBackupForRetry()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);
        store.FailWrites = true;

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Failed, r.Outcome);
        Assert.True(r.NeedsRetry);
        Assert.NotNull(store.Load());
    }

    [Fact]
    public void Restore_WhenUnavailable_KeepsBackup()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);
        store.IsAvailable = false;

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Unavailable, r.Outcome);
        Assert.NotNull(store.Load());
    }

    [Fact]
    public void Restore_Retry_AfterTransientFailure_Succeeds()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);
        store.FailWrites = true;
        Assert.Equal(SystemProxyRestoreOutcome.Failed, mgr.Restore().Outcome);

        store.FailWrites = false;
        SystemProxyRestoreResult retry = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Restored, retry.Outcome);
        Assert.Null(store.Load());
    }

    // ---- status / drift / crash recovery -----------------------------------------------------

    [Fact]
    public void GetStatus_NotManaged_ReportsUnmanaged()
    {
        (SystemProxyManager mgr, _) = New(WinInetProxySettings.Direct);

        SystemProxyStatus s = mgr.GetStatus();

        Assert.True(s.Available);
        Assert.False(s.ManagedByVelocix);
        Assert.False(s.Drifted);
    }

    [Fact]
    public void GetStatus_Managed_ReportsAppliedServer()
    {
        (SystemProxyManager mgr, _) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);

        SystemProxyStatus s = mgr.GetStatus();

        Assert.True(s.ManagedByVelocix);
        Assert.Equal(VelocixProxy, s.AppliedProxyServer);
        Assert.False(s.Drifted);
        Assert.NotNull(s.BackupCapturedAt);
    }

    [Fact]
    public void GetStatus_DetectsDriftWhenSomethingElseChangesTheProxy()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);

        // Someone else changes the live proxy while VELOCIX is managing it.
        store.Write(new WinInetProxySettings { ProxyEnabled = true, ProxyServer = "other:3128", DirectConnection = false });

        SystemProxyStatus s = mgr.GetStatus();

        Assert.True(s.ManagedByVelocix);
        Assert.True(s.Drifted);
    }

    [Fact]
    public void Restore_DoesNotOverwriteReplacementProxy()
    {
        var (manager, store) = New(WinInetProxySettings.Direct);
        Assert.True(manager.Apply(VelocixProxy, true).Succeeded);
        var replacement = WinInetProxySettings.VelocixProxy("other:3128", "example.test");
        store.Write(replacement);
        Assert.True(manager.Restore().Succeeded);
        Assert.Equal(replacement, store.Current);
        Assert.Null(store.Load());
    }

    [Fact]
    public void CombinedConsent_DoesNotOverridePac()
    {
        var (manager, store) = New(WinInetProxySettings.Direct with
            { AutoDetect = true, AutoConfigUrl = "https://example.test/proxy.pac" });
        Assert.False(manager.Apply(VelocixProxy, true, consentToPauseAutoDetect: true).Succeeded);
        Assert.Equal(0, store.WriteCount);
    }

    [Fact]
    public void CrashRecovery_NewManagerFindsPersistedBackupAndRestores()
    {
        // First manager applies and "crashes" (we drop the reference but keep the shared store,
        // which models the on-disk backup surviving the crash).
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var first = new SystemProxyManager(store, store);
        first.Apply(VelocixProxy, userConsent: true);

        // Fresh manager over the same durable store, as on the next app start.
        var recovered = new SystemProxyManager(store, store);
        Assert.True(recovered.GetStatus().ManagedByVelocix);

        SystemProxyRestoreResult r = recovered.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Restored, r.Outcome);
        Assert.Equal(WinInetProxySettings.Direct, store.Current);
    }

    [Fact]
    public void Apply_EmptyEndpoint_Throws()
    {
        (SystemProxyManager mgr, _) = New();
        Assert.Throws<ArgumentException>(() => mgr.Apply("   ", userConsent: true));
    }

    // ---- honest apply verification (VELO-56, review M2) --------------------------------------

    [Fact]
    public void Apply_WhenWriteSilentlyDoesNotTake_ReportsVerifyFailedAndKeepsBackup()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        // The OS accepts the write (no throw) but the proxy never actually changes.
        store.StickyValue = WinInetProxySettings.Direct;

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.VerifyFailed, r.Outcome);
        Assert.True(r.NeedsRetry);
        Assert.False(r.Succeeded);
        // Backup is kept so the user can stop/restore even though we are in an unknown state.
        Assert.NotNull(store.Load());
    }

    [Fact]
    public void Apply_ReAssert_WhenWriteSilentlyDoesNotTake_ReportsVerifyFailed()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        mgr.Apply(VelocixProxy, userConsent: true);
        // Now managed; freeze the live value so re-asserting a new endpoint cannot take effect.
        store.StickyValue = store.Current;

        SystemProxyApplyResult r = mgr.Apply("127.0.0.1:19090", userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.VerifyFailed, r.Outcome);
        Assert.NotNull(store.Load());
    }

    [Fact]
    public void Apply_IgnoresNormalisedNonEssentialBits_StillReportsApplied()
    {
        (SystemProxyManager mgr, InMemorySystemProxyStore store) = New(WinInetProxySettings.Direct);
        // Simulate WinINET normalising the DIRECT bit back on: proxy + endpoint are correct,
        // only the non-essential DirectConnection flag differs from what VELOCIX wrote.
        store.StickyValue = WinInetProxySettings.VelocixProxy(VelocixProxy, SystemProxyManager.DefaultBypass) with { DirectConnection = true };

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Applied, r.Outcome);
    }

    // ---- never-throws contract under store/backup I/O failure (VELO-56, review M1) -----------

    [Fact]
    public void GetStatus_WhenLiveReadThrows_DoesNotThrowAndReportsUnknownCurrent()
    {
        var backup = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var mgr = new SystemProxyManager(new ReadThrowingStore(), backup);

        SystemProxyStatus s = mgr.GetStatus();

        Assert.True(s.Available);
        Assert.Null(s.Current);
        Assert.False(s.Drifted);
    }

    [Fact]
    public void Apply_WhenBackupCannotBePersisted_ChangesNothing()
    {
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var mgr = new SystemProxyManager(store, new ThrowingBackupStore());

        SystemProxyApplyResult r = mgr.Apply(VelocixProxy, userConsent: true);

        Assert.Equal(SystemProxyApplyOutcome.Failed, r.Outcome);
        Assert.Equal(0, store.WriteCount);                       // nothing written without a recoverable backup
        Assert.Equal(WinInetProxySettings.Direct, store.Current);
    }

    [Fact]
    public void Restore_WhenBackupLoadThrows_ReportsFailedWithoutOverwriting()
    {
        var store = new InMemorySystemProxyStore(WinInetProxySettings.Direct);
        var mgr = new SystemProxyManager(store, new ThrowingBackupStore());

        SystemProxyRestoreResult r = mgr.Restore();

        Assert.Equal(SystemProxyRestoreOutcome.Failed, r.Outcome);
        Assert.Equal(0, store.WriteCount);
    }

    private sealed class ReadThrowingStore : ISystemProxyStore
    {
        public bool IsAvailable => true;
        public bool IsManagedByPolicy => false;
        public WinInetProxySettings Read() => throw new SystemProxyStoreException("simulated read failure");
        public void Write(WinInetProxySettings settings) => throw new SystemProxyStoreException("unused");
    }

    private sealed class ThrowingBackupStore : ISystemProxyBackupStore
    {
        public SystemProxyBackup? Load() => throw new IOException("simulated backup load failure");
        public void Save(SystemProxyBackup backup) => throw new IOException("simulated backup save failure");
        public void Clear() => throw new IOException("simulated backup clear failure");
    }
}
