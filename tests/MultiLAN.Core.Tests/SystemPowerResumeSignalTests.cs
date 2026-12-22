using MultiLAN.Core.Detection;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Tests for the production power-resume signal (VELO-69, docs/adr/0016) driven through
/// its synthetic attach/detach seam — the OS power event itself is never waited on (that
/// would make the suite depend on real sleep/resume activity, and the native source only
/// exists on Windows). The default (real platform source) wiring is covered by a
/// construct/dispose smoke test only, plus SDK-constant contract tests that pin the
/// winuser.h / WinNT.h values the Windows-only code path transcribes (same pattern as
/// the WFP contract tests).
/// </summary>
public class SystemPowerResumeSignalTests
{
    /// <summary>
    /// Synthetic stand-in for the platform power source: records subscription and raises
    /// the requested <see cref="PowerBroadcastKind"/> on demand.
    /// </summary>
    private sealed class SyntheticPowerSource
    {
        private Action<PowerBroadcastKind>? _handler;
        public int AttachCalls;
        public int DetachCalls;
        public bool HasSubscriber => _handler is not null;

        public void Attach(Action<PowerBroadcastKind> handler) { AttachCalls++; _handler = handler; }
        public void Detach() { DetachCalls++; _handler = null; }
        public void Raise(PowerBroadcastKind kind) => _handler?.Invoke(kind);
    }

    [Fact]
    public void SyntheticSource_ForwardsResumeFamilyNotificationsToResumed()
    {
        var source = new SyntheticPowerSource();
        using var signal = new SystemPowerResumeSignal(source.Attach, source.Detach);

        int notifications = 0;
        signal.Resumed += (_, _) => notifications++;

        // The resume family the OS raises around one resume (typically automatic first,
        // then user-input, plus the display power-setting change) — every one surfaces.
        source.Raise(PowerBroadcastKind.ResumeAutomatic);
        source.Raise(PowerBroadcastKind.ResumeSuspend);
        source.Raise(PowerBroadcastKind.ResumeCritical);
        source.Raise(PowerBroadcastKind.PowerSettingChanged);

        Assert.Equal(4, notifications);
        Assert.Equal(4, signal.OsNotificationCount);
        Assert.Equal(1, source.AttachCalls); // subscribed exactly once, at construction
    }

    [Fact]
    public void SuspendingNotification_IsObservedButNeverRaisesResumed()
    {
        var source = new SyntheticPowerSource();
        using var signal = new SystemPowerResumeSignal(source.Attach, source.Detach);

        int notifications = 0;
        signal.Resumed += (_, _) => notifications++;

        // PBT_APMSUSPEND: there is nothing to re-detect before the machine goes down —
        // observed (counted for diagnostics) but not surfaced.
        source.Raise(PowerBroadcastKind.Suspending);

        Assert.Equal(0, notifications);
        Assert.Equal(1, signal.OsNotificationCount);

        // The next resume still surfaces normally after a suspend notice.
        source.Raise(PowerBroadcastKind.ResumeAutomatic);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void Dispose_UnsubscribesFromTheSource_AndIsIdempotent()
    {
        var source = new SyntheticPowerSource();
        var signal = new SystemPowerResumeSignal(source.Attach, source.Detach);

        int notifications = 0;
        signal.Resumed += (_, _) => notifications++;

        signal.Dispose();
        signal.Dispose(); // idempotent: the source is detached only once

        Assert.Equal(1, source.DetachCalls);
        Assert.False(source.HasSubscriber);

        // A late OS notification (the source raising after detach) reaches nothing.
        source.Raise(PowerBroadcastKind.ResumeAutomatic);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void FaultySubscriber_DoesNotEscapeIntoTheSourcePath()
    {
        var source = new SyntheticPowerSource();
        using var signal = new SystemPowerResumeSignal(source.Attach, source.Detach);

        signal.Resumed += (_, _) => throw new InvalidOperationException("faulty consumer");

        // The exception is contained: the OS event path (and with it the service) survives.
        source.Raise(PowerBroadcastKind.ResumeAutomatic);

        Assert.Equal(1, signal.OsNotificationCount);
    }

    [Fact]
    public void MismatchedSeam_ThrowsArgumentException()
    {
        // The seam contract: attach and detach are provided together (or both null for
        // the platform default). One-sided injection is a programming error.
        var source = new SyntheticPowerSource();
        Assert.Throws<ArgumentException>(() => new SystemPowerResumeSignal(source.Attach, null));
        Assert.Throws<ArgumentException>(() => new SystemPowerResumeSignal(null, source.Detach));
        Assert.Equal(0, source.AttachCalls); // nothing was wired before the rejection
    }

    [Fact]
    public void Diagnostics_SyntheticSeam_ReportsNoPlatformSource()
    {
        // VELO-74: a signal wired through the test seam has no OS power source — the
        // diagnostics must say so (HasPlatformSource false) instead of claiming a
        // registration outcome that was never attempted.
        var source = new SyntheticPowerSource();
        using var signal = new SystemPowerResumeSignal(source.Attach, source.Detach);

        Assert.IsAssignableFrom<IPowerResumeSignalDiagnostics>(signal);
        Assert.False(signal.HasPlatformSource);
        Assert.Null(signal.PlatformSourceFailure);
    }

    [Fact]
    public void Diagnostics_DefaultConstructor_MatchesThePlatformBoundary()
    {
        // VELO-74: the production wiring's diagnostics follow the ADR 0016 platform
        // boundary — the Windows source exists (and reports its own registration
        // diagnostic) on Windows; on other OSes no source is wired at all. Whether the
        // OS ever delivers messages stays the runbook §10 real-machine gate — asserted
        // here only is which side of that boundary the diagnostics report.
        using var signal = new SystemPowerResumeSignal();

        if (OperatingSystem.IsWindows())
        {
            Assert.True(signal.HasPlatformSource); // the source object exists; registration outcome is its own diagnostic
            Assert.True(signal.PlatformSourceFailure is null
                || signal.PlatformSourceFailure.Length > 0); // null = clean, otherwise a reason — never empty
        }
        else
        {
            Assert.False(signal.HasPlatformSource);
            Assert.Null(signal.PlatformSourceFailure);
        }
    }

    [Fact]
    public void DefaultSource_ConstructAndDispose_DoesNotThrow()
    {
        // Smoke test for the production wiring: on Windows the real notification source
        // (hidden window + pump thread + registrations) is constructed and released; on
        // other OSes no source is wired and the signal simply never fires. Either way
        // construct + subscribe + dispose must not throw, and dispose is idempotent.
        //
        // The notification count is deliberately NOT asserted. On real Windows the OS can
        // deliver a WM_POWERBROADCAST at any time after the registrations — e.g. a
        // PBT_POWERSETTINGCHANGE for GUID_CONSOLE_DISPLAY_STATE, which ADR 0016 (決定 2.3)
        // notes also fires on ordinary display-idle cycles — and one dispatched between
        // the subscription and Dispose legitimately raises Resumed. A zero-count assertion
        // would race those OS events and flake on CI (as it did on the VELO-80 / PR #68
        // Windows CI run). Whether the OS ever raises a resume on a given machine stays
        // the docs/ACCEPTANCE_RUNBOOK.md §10 real-machine gate; the periodic re-detection
        // remains the fallback by design (docs/adr/0016).
        using var signal = new SystemPowerResumeSignal();
        signal.Resumed += (_, _) => { }; // subscribing must not throw; delivery is up to the OS
        signal.Dispose();
        signal.Dispose(); // idempotent
    }

    // ---- SDK-constant contract tests (internal source; pinned so an edit is caught) ----

    [Fact]
    public void WindowsSdkConstants_MatchTheDocumentedWinUserValues()
    {
        // winuser.h / WinNT.h values transcribed by WindowsPowerNotificationSource.
        // Live delivery on real hardware is still the §10 gate — these pin the constants.
        Assert.Equal(0x0218u, WindowsPowerNotificationSource.WmPowerBroadcast); // WM_POWERBROADCAST
        Assert.Equal(0x0012u, WindowsPowerNotificationSource.WmQuit);           // WM_QUIT
        Assert.Equal(0x0004u, WindowsPowerNotificationSource.PbtApmsuspend);    // PBT_APMSUSPEND
        Assert.Equal(0x0006u, WindowsPowerNotificationSource.PbtApmresumeCritical);
        Assert.Equal(0x0007u, WindowsPowerNotificationSource.PbtApmresumeSuspend);
        Assert.Equal(0x0012u, WindowsPowerNotificationSource.PbtApmresumeAutomatic);
        Assert.Equal(0x8013u, WindowsPowerNotificationSource.PbtPowersettingChange);
        Assert.Equal(0x0000u, WindowsPowerNotificationSource.DeviceNotifyWindowHandle);
        Assert.Equal(new IntPtr(-3), WindowsPowerNotificationSource.HwndMessage); // HWND_MESSAGE
        // GUID_CONSOLE_DISPLAY_STATE (WinNT.h) — Guid.ToString() renders lowercase.
        Assert.Equal("6fe69556-704a-47a0-8f24-c28d936fda47",
            WindowsPowerNotificationSource.ConsoleDisplayState.ToString());
    }

    [Fact]
    public void ClassifyPowerBroadcast_MapsSdkMessagesToKinds_AndIgnoresOthers()
    {
        static IntPtr Code(long value) => new(value);

        Assert.Equal(PowerBroadcastKind.Suspending,
            WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(WindowsPowerNotificationSource.PbtApmsuspend)));
        Assert.Equal(PowerBroadcastKind.ResumeCritical,
            WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(WindowsPowerNotificationSource.PbtApmresumeCritical)));
        Assert.Equal(PowerBroadcastKind.ResumeSuspend,
            WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(WindowsPowerNotificationSource.PbtApmresumeSuspend)));
        Assert.Equal(PowerBroadcastKind.ResumeAutomatic,
            WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(WindowsPowerNotificationSource.PbtApmresumeAutomatic)));
        Assert.Equal(PowerBroadcastKind.PowerSettingChanged,
            WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(WindowsPowerNotificationSource.PbtPowersettingChange)));

        // Power events VELOCIX does not care about (e.g. PBT_APMPOWERSTATUSCHANGE = 0xA,
        // battery status) map to null — the WndProc defers them to DefWindowProc.
        Assert.Null(WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(0x000A)));
        Assert.Null(WindowsPowerNotificationSource.ClassifyPowerBroadcast(Code(0x9999)));
    }
}
