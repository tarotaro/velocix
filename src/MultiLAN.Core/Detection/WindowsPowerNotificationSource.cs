using System.Runtime.InteropServices;

namespace MultiLAN.Core.Detection;

/// <summary>
/// The Windows power-notification source behind <see cref="SystemPowerResumeSignal"/>
/// (VELO-69, docs/adr/0016): a message-only window (<c>HWND_MESSAGE</c> parent) on a
/// dedicated background pump thread, registered for the two user-mode
/// <c>WM_POWERBROADCAST</c> mechanisms Windows exposes without admin rights, drivers or
/// Windows setting changes:
/// <list type="bullet">
/// <item><c>RegisterSuspendResumeNotification(hwnd, DEVICE_NOTIFY_WINDOW_HANDLE)</c> —
/// the suspend/resume family: <c>PBT_APMSUSPEND</c> (0x4), <c>PBT_APMRESUMECRITICAL</c>
/// (0x6), <c>PBT_APMRESUMESUSPEND</c> (0x7) and <c>PBT_APMRESUMEAUTOMATIC</c> (0x12).
/// Per the Windows documentation <c>PBT_APMRESUMEAUTOMATIC</c> is sent <b>every time</b>
/// the system resumes — the primary resume signal.</item>
/// <item><c>RegisterPowerSettingNotification(hwnd, GUID_CONSOLE_DISPLAY_STATE,
/// DEVICE_NOTIFY_WINDOW_HANDLE)</c> — <c>PBT_POWERSETTINGCHANGE</c> (0x8013) for the
/// console display state, which re-initialises on resume (the mechanism VELO-69 names;
/// see docs/adr/0016 for the accepted display-idle trade-off).</item>
/// </list>
///
/// <b>Honest boundary (docs/adr/0016).</b> This class is the part of VELO-69 that only
/// real Windows hardware can verify: the signatures/constants below are transcribed from
/// the Windows SDK (winuser.h / winnt.h) and pinned by <c>SystemPowerResumeSignalTests</c>,
/// but whether the OS actually delivers the messages on a given machine (and with what
/// latency after resume) is a Windows real-machine acceptance item
/// (<c>docs/ACCEPTANCE_RUNBOOK.md</c> §10), NOT verified by this change. WM_POWERBROADCAST
/// also does not distinguish low-power states (sleep vs hibernate vs modern standby) —
/// nor does this class claim to.
///
/// <b>Fail-safe by construction.</b> Every native failure (window creation, either
/// registration, the pump itself) is recorded in <see cref="Failure"/> and, per API, in
/// <see cref="RegistrationResults"/>, and degrades to "no source": nothing here throws into the caller (the signal's constructor) or the
/// message pump, so a machine where power notifications cannot be wired still runs —
/// the consumer's periodic re-detection fallback covers the gap.
///
/// <b>Threading.</b> The window, its registrations and their release all live on the
/// pump thread (window affinity). <see cref="Attach"/> waits (bounded, 5 s) for the
/// thread to report so "subscribed at construction" holds; <see cref="Detach"/> posts
/// <c>WM_QUIT</c> to the thread and joins it (bounded, 5 s). Exactly one source may be
/// active per process (the service registers one DI singleton); a second concurrent
/// <see cref="Attach"/> throws rather than silently misrouting messages.
/// </summary>
internal sealed class WindowsPowerNotificationSource
{
    // ---- Windows SDK constants (winuser.h / winnt.h) — pinned by SystemPowerResumeSignalTests ----

    /// <summary><c>WM_POWERBROADCAST</c> (0x218 / 536): the power-management broadcast message.</summary>
    internal const uint WmPowerBroadcast = 0x0218;

    /// <summary>
    /// <c>WM_QUIT</c> (0x0012): posted to the pump thread to end the message loop.
    /// Note the numeric coincidence with <see cref="PbtApmresumeAutomatic"/> (also 0x12):
    /// WM_QUIT is a <c>message</c> value, PBT_APMRESUMEAUTOMATIC a <c>wParam</c> value —
    /// different namespaces, no conflict.
    /// </summary>
    internal const uint WmQuit = 0x0012;

    /// <summary><c>PBT_APMSUSPEND</c> (0x4): the system is suspending operation.</summary>
    internal const uint PbtApmsuspend = 0x0004;

    /// <summary><c>PBT_APMRESUMECRITICAL</c> (0x6): resumed after a critical suspension.</summary>
    internal const uint PbtApmresumeCritical = 0x0006;

    /// <summary><c>PBT_APMRESUMESUSPEND</c> (0x7): resumed from a low-power state (user-input resume).</summary>
    internal const uint PbtApmresumeSuspend = 0x0007;

    /// <summary><c>PBT_APMRESUMEAUTOMATIC</c> (0x12): resumed from a low-power state — sent on every resume.</summary>
    internal const uint PbtApmresumeAutomatic = 0x0012;

    /// <summary><c>PBT_POWERSETTINGCHANGE</c> (0x8013 / 32787): a registered power setting changed.</summary>
    internal const uint PbtPowersettingChange = 0x8013;

    /// <summary><c>DEVICE_NOTIFY_WINDOW_HANDLE</c> (0x0): deliver notifications as window messages.</summary>
    internal const uint DeviceNotifyWindowHandle = 0x0000;

    /// <summary><c>HWND_MESSAGE</c> (-3): the parent that makes a window message-only (never displayed).</summary>
    internal static readonly IntPtr HwndMessage = new(-3);

    /// <summary><c>PM_NOREMOVE</c> (0x0): peek without removing (used to force message-queue creation).</summary>
    internal const uint PbNoRemove = 0x0000;

    /// <summary>The message-only window class name (unique to VELOCIX).</summary>
    internal const string WindowClassName = "VelocixPowerResumeSignalWindow";

    /// <summary>
    /// <c>GUID_CONSOLE_DISPLAY_STATE</c> (WinNT.h): the console display state — the
    /// power setting VELOCIX registers for <c>PBT_POWERSETTINGCHANGE</c>. The display
    /// re-initialises on resume, so the change accompanies every resume on desktop
    /// systems (docs/adr/0016: accepted trade-off — display-idle cycles also arrive and
    /// cause one extra idempotent, coalesced re-detection each).
    /// </summary>
    internal static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    // ---- Instance state (all mutation on the Attach/Detach/pump-thread paths) ----

    /// <summary>The one active source in this process (WndProc routing; see Attach).</summary>
    private static WindowsPowerNotificationSource? s_active;

    private static readonly WndProcDelegate WndProcHandler = WndProc; // Kept alive: the native side holds this function pointer.

    private readonly IPowerNotificationNativeApi _native;
    private readonly object _diagnosticsLock = new();
    private readonly List<PowerNotificationRegistrationResult> _results = new()
    {
        new(PowerNotificationApis.RegisterWindowClass, PowerNotificationRegistrationStatus.NotAttempted),
        new(PowerNotificationApis.CreateWindow, PowerNotificationRegistrationStatus.NotAttempted),
        new(PowerNotificationApis.SuspendResume, PowerNotificationRegistrationStatus.NotAttempted),
        new(PowerNotificationApis.PowerSetting, PowerNotificationRegistrationStatus.NotAttempted),
    };
    private string? _failure;

    private int _attachState; // 0 = idle, 1 = attached, 2 = detached (Interlocked).
    private Action<PowerBroadcastKind>? _handler;
    private Thread? _thread;
    private uint _threadId;
    private ManualResetEventSlim? _ready;
    private IntPtr _hwnd;
    private bool _classRegistered;
    private IntPtr _suspendResumeRegistration;
    private IntPtr _powerSettingRegistration;

    internal WindowsPowerNotificationSource()
        : this(new Win32Api())
    {
    }

    /// <param name="native">The native calls; tests inject a fake (VELO-90).</param>
    internal WindowsPowerNotificationSource(IPowerNotificationNativeApi native)
        => _native = native ?? throw new ArgumentNullException(nameof(native));

    /// <summary>
    /// Diagnostic naming every recorded failure, in order (null = attached cleanly).
    /// Set on any native failure; the failure never propagates (fail-safe by design).
    /// Safe to log: API names, Win32 error codes and exception type names only.
    /// </summary>
    internal string? Failure
    {
        get { lock (_diagnosticsLock) return _failure; }
    }

    /// <summary>Per-API outcomes, in call order (snapshot; VELO-90).</summary>
    internal IReadOnlyList<PowerNotificationRegistrationResult> RegistrationResults
    {
        get { lock (_diagnosticsLock) return _results.ToArray(); }
    }

    private void AddFailure(string description)
    {
        lock (_diagnosticsLock)
            _failure = _failure is null ? description : $"{_failure} {description}";
    }

    private void Record(PowerNotificationRegistrationResult result)
    {
        lock (_diagnosticsLock)
        {
            int index = _results.FindIndex(r => r.Api == result.Api);
            if (index < 0) _results.Add(result);
            else _results[index] = result;
        }
    }

    /// <summary>Records the outcome of one native call; returns <paramref name="succeeded"/>.</summary>
    private bool RecordCall(string api, bool succeeded, int win32Error)
    {
        if (succeeded)
        {
            Record(new(api, PowerNotificationRegistrationStatus.Succeeded));
            return true;
        }
        Record(new(api, PowerNotificationRegistrationStatus.Failed, win32Error));
        AddFailure($"{api} failed (Win32 error {win32Error}).");
        return false;
    }

    /// <summary>Wires the handler and starts the pump thread (bounded wait for readiness).</summary>
    internal void Attach(Action<PowerBroadcastKind> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (Interlocked.CompareExchange(ref _attachState, 1, 0) != 0)
            throw new InvalidOperationException("The power notification source is already attached.");
        if (Interlocked.CompareExchange(ref s_active, this, null) is not null)
        {
            _attachState = 0;
            throw new InvalidOperationException(
                "Another Windows power notification source is already active in this process " +
                "(VELOCIX registers exactly one).");
        }

        _handler = handler;
        _ready = new ManualResetEventSlim(false);
        _thread = new Thread(Pump) { IsBackground = true, Name = "Velocix.PowerResume" };
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(5)))
        {
            // Degenerate path: the pump thread did not report within the bound. Leave the
            // source inactive (Failure records it); the background thread dies with the
            // process and the consumer's periodic fallback covers the gap.
            AddFailure("Power notification pump thread did not become ready within 5 s.");
        }
    }

    /// <summary>
    /// Releases the source: stops WndProc routing, posts <c>WM_QUIT</c> to the pump
    /// thread and joins it (bounded) so the native teardown runs on the owning thread.
    /// Idempotent; safe from any thread.
    /// </summary>
    internal void Detach()
    {
        if (Interlocked.Exchange(ref _attachState, 2) != 1)
            return; // Not attached (or already detached).

        Interlocked.CompareExchange(ref s_active, null, this); // Stop routing before the thread winds down.
        _handler = null;

        Thread? thread = _thread;
        uint threadId = _threadId;
        if (thread is not null && threadId != 0)
        {
            try { _native.PostQuit(threadId); }
            catch (Exception) { /* best-effort; the pump thread's own loop ends with the process */ }
            try { thread.Join(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { /* The pump contains its own failures. */ }
        }
        // Degenerate path: if the pump thread did not finish within the bound (it was
        // stuck before window creation), its native objects are released with the
        // process; unregistering from this thread would race the pump's own cleanup.
    }

    private void OnNotification(PowerBroadcastKind kind) => Volatile.Read(ref _handler)?.Invoke(kind);

    // ---- Pump thread ------------------------------------------------------------------

    private void Pump()
    {
        string? currentApi = null; // the call in progress, so an exception can be attributed to it
        try
        {
            // Force message-queue creation BEFORE signalling readiness: Detach's
            // PostThreadMessage(WM_QUIT) must always find a queue (a thread without a
            // queue is not guaranteed to receive posted messages).
            _threadId = _native.PrepareMessageQueue();

            currentApi = PowerNotificationApis.RegisterWindowClass;
            _classRegistered = _native.RegisterWindowClass(out int error);
            if (!RecordCall(currentApi, _classRegistered, error))
                return;

            // Message-only window: HWND_MESSAGE parent, no style, never displayed.
            currentApi = PowerNotificationApis.CreateWindow;
            _hwnd = _native.CreateMessageWindow(out error);
            if (!RecordCall(currentApi, _hwnd != IntPtr.Zero, error))
                return;

            // Suspend/resume family (the primary resume mechanism).
            currentApi = PowerNotificationApis.SuspendResume;
            _suspendResumeRegistration = _native.RegisterSuspendResume(_hwnd, out error);
            RecordCall(currentApi, _suspendResumeRegistration != IntPtr.Zero, error);

            // Power-setting changes (PBT_POWERSETTINGCHANGE for the console display state).
            // The two registrations are independent: either one failing leaves the other
            // working, so both are always attempted and the pump keeps running.
            currentApi = PowerNotificationApis.PowerSetting;
            _powerSettingRegistration = _native.RegisterPowerSetting(_hwnd, out error);
            RecordCall(currentApi, _powerSettingRegistration != IntPtr.Zero, error);

            _ready!.Set(); // Attach unblocks: subscription attempt complete (success or recorded failure).

            // Message pump until WM_QUIT (posted by Detach) or a GetMessage error.
            currentApi = PowerNotificationApis.MessageLoop;
            if (!_native.RunMessageLoop(out error))
                RecordCall(currentApi, succeeded: false, error);
        }
        catch (Exception ex)
        {
            // Never throw on a background thread: record and degrade to "no source". Only the
            // exception type is kept — its message is not controlled here and reaches the log.
            string exceptionType = ex.GetType().Name;
            if (currentApi is not null)
                Record(new(currentApi, PowerNotificationRegistrationStatus.Failed, ExceptionType: exceptionType));
            AddFailure($"Power notification pump crashed in {currentApi ?? "message queue setup"} ({exceptionType}).");
        }
        finally
        {
            CleanupNative();          // Window-affine teardown, on this thread.
            try { _ready?.Set(); }    // In case Attach is still waiting on an early-failure path.
            catch (Exception) { }
        }
    }

    private void CleanupNative()
    {
        if (_powerSettingRegistration != IntPtr.Zero)
        {
            try { _native.UnregisterPowerSetting(_powerSettingRegistration); }
            catch (Exception) { /* best-effort; the process is tearing down */ }
            _powerSettingRegistration = IntPtr.Zero;
        }
        if (_suspendResumeRegistration != IntPtr.Zero)
        {
            try { _native.UnregisterSuspendResume(_suspendResumeRegistration); }
            catch (Exception) { /* best-effort; the process is tearing down */ }
            _suspendResumeRegistration = IntPtr.Zero;
        }
        if (_hwnd != IntPtr.Zero)
        {
            try { _native.DestroyMessageWindow(_hwnd); }
            catch (Exception) { /* best-effort */ }
            _hwnd = IntPtr.Zero;
        }
        if (_classRegistered)
        {
            try { _native.UnregisterWindowClass(); }
            catch (Exception) { /* best-effort */ }
            _classRegistered = false;
        }
    }

    // ---- WndProc ----------------------------------------------------------------------

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmPowerBroadcast)
        {
            WindowsPowerNotificationSource? source = Volatile.Read(ref s_active);
            PowerBroadcastKind? kind = ClassifyPowerBroadcast(wParam);
            if (source is not null && kind is { } observed)
            {
                try { source.OnNotification(observed); }
                catch (Exception) { /* Never throw through the message pump — the service must survive. */ }
                return new IntPtr(1); // TRUE: the message was processed (WM_POWERBROADCAST contract).
            }
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Maps a <c>WM_POWERBROADCAST</c> <c>wParam</c> to a <see cref="PowerBroadcastKind"/>;
    /// null for power events VELOCIX does not care about (e.g. <c>PBT_APMPOWERSTATUSCHANGE</c>
    /// battery-status changes — not a network-relevant power transition).
    /// </summary>
    internal static PowerBroadcastKind? ClassifyPowerBroadcast(IntPtr wParam)
    {
        long code = wParam.ToInt64();
        return code switch
        {
            PbtApmsuspend => PowerBroadcastKind.Suspending,
            PbtApmresumeCritical => PowerBroadcastKind.ResumeCritical,
            PbtApmresumeSuspend => PowerBroadcastKind.ResumeSuspend,
            PbtApmresumeAutomatic => PowerBroadcastKind.ResumeAutomatic,
            PbtPowersettingChange => PowerBroadcastKind.PowerSettingChanged,
            _ => null,
        };
    }

    // ---- P/Invoke surface (user32.dll / kernel32.dll) -----------------------------------
    // Signatures transcribed from the Windows SDK (winuser.h / libloaderapi.h); the
    // constants above are pinned by SystemPowerResumeSignalTests. Live delivery on real
    // hardware is the docs/ACCEPTANCE_RUNBOOK.md §10 gate — not verified by this change.

    /// <summary>The production <see cref="IPowerNotificationNativeApi"/>: the P/Invokes below.</summary>
    private sealed class Win32Api : IPowerNotificationNativeApi
    {
        public uint PrepareMessageQueue()
        {
            PeekMessage(out _, IntPtr.Zero, 0, 0, PbNoRemove);
            return GetCurrentThreadId();
        }

        public bool RegisterWindowClass(out int win32Error)
        {
            var classEx = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcHandler),
                hInstance = GetModuleHandle(null),
                lpszClassName = WindowClassName,
            };
            bool registered = RegisterClassExW(ref classEx) != 0;
            win32Error = registered ? 0 : Marshal.GetLastWin32Error();
            return registered;
        }

        public IntPtr CreateMessageWindow(out int win32Error)
        {
            IntPtr module = GetModuleHandle(null);
            return WithError(CreateWindowExW(
                0, WindowClassName, null, 0, 0, 0, 0, 0,
                HwndMessage, IntPtr.Zero, module, IntPtr.Zero), out win32Error);
        }

        public IntPtr RegisterSuspendResume(IntPtr window, out int win32Error)
            => WithError(RegisterSuspendResumeNotification(window, DeviceNotifyWindowHandle), out win32Error);

        public IntPtr RegisterPowerSetting(IntPtr window, out int win32Error)
        {
            Guid displayState = ConsoleDisplayState;
            return WithError(
                RegisterPowerSettingNotification(window, ref displayState, DeviceNotifyWindowHandle), out win32Error);
        }

        public bool RunMessageLoop(out int win32Error)
        {
            while (true)
            {
                int result = GetMessage(out MSG message, IntPtr.Zero, 0, 0);
                if (result is 0 or -1)
                {
                    win32Error = result == 0 ? 0 : Marshal.GetLastWin32Error();
                    return result == 0; // 0 = WM_QUIT
                }
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }

        public void PostQuit(uint threadId) => PostThreadMessage(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        public void UnregisterPowerSetting(IntPtr registration) => UnregisterPowerSettingNotification(registration);
        public void UnregisterSuspendResume(IntPtr registration) => UnregisterSuspendResumeNotification(registration);
        public void DestroyMessageWindow(IntPtr window) => DestroyWindow(window);
        public void UnregisterWindowClass() => UnregisterClassW(WindowClassName, GetModuleHandle(null));

        /// <summary>Captures the error of the call that just returned <paramref name="handle"/>.</summary>
        private static IntPtr WithError(IntPtr handle, out int win32Error)
        {
            win32Error = handle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            return handle;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterSuspendResumeNotification(IntPtr hRecipient, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterSuspendResumeNotification(IntPtr hNotify);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr hNotify);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
