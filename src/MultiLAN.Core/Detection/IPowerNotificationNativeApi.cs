namespace MultiLAN.Core.Detection;

/// <summary>
/// The native calls behind <see cref="WindowsPowerNotificationSource"/> (VELO-90), as a seam
/// so tests can fail each registration on any OS. Production uses the P/Invoke implementation
/// nested in that class. Every method except <see cref="PostQuit"/> runs on the pump thread;
/// a failing call returns zero/false and reports its Win32 error.
/// </summary>
internal interface IPowerNotificationNativeApi
{
    /// <summary>Creates the calling thread's message queue and returns the thread id.</summary>
    uint PrepareMessageQueue();

    bool RegisterWindowClass(out int win32Error);
    IntPtr CreateMessageWindow(out int win32Error);
    IntPtr RegisterSuspendResume(IntPtr window, out int win32Error);
    IntPtr RegisterPowerSetting(IntPtr window, out int win32Error);

    /// <summary>Pumps messages until WM_QUIT (true) or a GetMessage error (false).</summary>
    bool RunMessageLoop(out int win32Error);

    /// <summary>Ends the message loop of <paramref name="threadId"/>; callable from any thread.</summary>
    void PostQuit(uint threadId);

    void UnregisterPowerSetting(IntPtr registration);
    void UnregisterSuspendResume(IntPtr registration);
    void DestroyMessageWindow(IntPtr window);
    void UnregisterWindowClass();
}
