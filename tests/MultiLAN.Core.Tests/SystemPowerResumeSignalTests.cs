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

    // ---- VELO-90: registration outcomes through the native seam ------------------------
    // Kept in this class: only one source may be active per process, and xunit runs the
    // tests of one class sequentially.

    /// <summary>Fake native API: fails (or throws in) the chosen calls, on any OS.</summary>
    private sealed class FakeNativeApi : IPowerNotificationNativeApi
    {
        private readonly ManualResetEventSlim _quit = new(false);

        public Dictionary<string, int> Errors { get; } = new();
        public string? ThrowIn { get; init; }
        public List<string> Released { get; } = new();

        private bool Call(string api, out int error)
        {
            if (ThrowIn == api) throw new InvalidOperationException("secret-detail");
            return !Errors.TryGetValue(api, out error);
        }

        private IntPtr Handle(string api, int value, out int error) => Call(api, out error) ? new IntPtr(value) : IntPtr.Zero;

        public uint PrepareMessageQueue() => 1;
        public bool RegisterWindowClass(out int e) => Call(PowerNotificationApis.RegisterWindowClass, out e);
        public IntPtr CreateMessageWindow(out int e) => Handle(PowerNotificationApis.CreateWindow, 10, out e);
        public IntPtr RegisterSuspendResume(IntPtr window, out int e) => Handle(PowerNotificationApis.SuspendResume, 11, out e);
        public IntPtr RegisterPowerSetting(IntPtr window, out int e) => Handle(PowerNotificationApis.PowerSetting, 12, out e);

        public bool RunMessageLoop(out int e)
        {
            if (!Call(PowerNotificationApis.MessageLoop, out e)) return false;
            _quit.Wait(TimeSpan.FromSeconds(10));
            return true;
        }

        public void PostQuit(uint threadId) => _quit.Set();
        public void UnregisterPowerSetting(IntPtr registration) => Released.Add("setting");
        public void UnregisterSuspendResume(IntPtr registration) => Released.Add("suspend");
        public void DestroyMessageWindow(IntPtr window) => Released.Add("window");
        public void UnregisterWindowClass() => Released.Add("class");
    }

    private static string Outcomes(SystemPowerResumeSignal signal)
        => string.Join(' ', signal.RegistrationResults.Select(r => r.Status switch
        {
            PowerNotificationRegistrationStatus.Succeeded => "ok",
            PowerNotificationRegistrationStatus.Failed => $"fail:{r.Win32Error?.ToString() ?? r.ExceptionType}",
            _ => "-",
        }));

    [Fact]
    public void Registration_AllSucceed_ReportsEachApi_AndReleasesEverything()
    {
        var native = new FakeNativeApi();
        var signal = new SystemPowerResumeSignal(new WindowsPowerNotificationSource(native));

        Assert.True(signal.HasPlatformSource);
        Assert.Null(signal.PlatformSourceFailure);
        Assert.Equal(
            new[] { "RegisterClassExW", "CreateWindowExW", "RegisterSuspendResumeNotification", "RegisterPowerSettingNotification" },
            signal.RegistrationResults.Select(r => r.Api));
        Assert.Equal("ok ok ok ok", Outcomes(signal));

        signal.Dispose();
        Assert.Equal(new[] { "setting", "suspend", "window", "class" }, native.Released);
    }

    [Theory]
    [InlineData(PowerNotificationApis.RegisterWindowClass, "fail:5 - - -")]
    [InlineData(PowerNotificationApis.CreateWindow, "ok fail:5 - -")]
    [InlineData(PowerNotificationApis.SuspendResume, "ok ok fail:5 ok")] // independent: the other is still attempted
    [InlineData(PowerNotificationApis.PowerSetting, "ok ok ok fail:5")]
    public void Registration_OneApiFails_IsClassifiedWithItsErrorCode(string api, string expected)
    {
        using var signal = new SystemPowerResumeSignal(
            new WindowsPowerNotificationSource(new FakeNativeApi { Errors = { [api] = 5 } }));

        Assert.Equal(expected, Outcomes(signal));
        Assert.Equal($"{api} failed (Win32 error 5).", signal.PlatformSourceFailure);
    }

    [Fact]
    public void Registration_BothNotificationsFail_NeitherFailureIsLost()
    {
        using var signal = new SystemPowerResumeSignal(new WindowsPowerNotificationSource(new FakeNativeApi
        {
            Errors = { [PowerNotificationApis.SuspendResume] = 5, [PowerNotificationApis.PowerSetting] = 87 },
        }));

        Assert.Equal("ok ok fail:5 fail:87", Outcomes(signal));
        Assert.Equal(
            "RegisterSuspendResumeNotification failed (Win32 error 5). RegisterPowerSettingNotification failed (Win32 error 87).",
            signal.PlatformSourceFailure);
    }

    [Fact]
    public void Registration_NativeCallThrows_IsContained_AndOnlyTheExceptionTypeIsKept()
    {
        var native = new FakeNativeApi { ThrowIn = PowerNotificationApis.PowerSetting };
        using var signal = new SystemPowerResumeSignal(new WindowsPowerNotificationSource(native));

        // Attach returns once the pump thread has cleaned up, so the state below is final.
        Assert.Equal("ok ok ok fail:InvalidOperationException", Outcomes(signal));
        Assert.DoesNotContain("secret-detail", signal.PlatformSourceFailure, StringComparison.Ordinal);
        Assert.Contains("RegisterPowerSettingNotification", signal.PlatformSourceFailure, StringComparison.Ordinal);
        Assert.Equal(new[] { "suspend", "window", "class" }, native.Released);
    }

    [Fact]
    public void MessageLoopFailure_IsAddedToTheResults()
    {
        var signal = new SystemPowerResumeSignal(new WindowsPowerNotificationSource(
            new FakeNativeApi { Errors = { [PowerNotificationApis.MessageLoop] = 6 } }));
        signal.Dispose(); // joins the pump thread: the loop's outcome is recorded by then

        Assert.Equal("ok ok ok ok fail:6", Outcomes(signal));
        Assert.Equal("GetMessageW failed (Win32 error 6).", signal.PlatformSourceFailure);
    }
}
