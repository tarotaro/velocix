namespace MultiLAN.Core.Detection;

/// <summary>
/// The power broadcast events a platform power-notification source can observe
/// (VELO-69, docs/adr/0016). On Windows these mirror the <c>WM_POWERBROADCAST</c>
/// <c>wParam</c> codes from winuser.h; the values are pinned to the SDK constants by
/// <c>SystemPowerResumeSignalTests</c> so an accidental edit is caught.
///
/// The kind exists so the <see cref="SystemPowerResumeSignal"/> source seam can
/// distinguish "observed" from "surfaced": a suspend notice is recorded for
/// diagnostics but never raises <see cref="IPowerResumeSignal.Resumed"/> (there is
/// nothing to re-detect before the machine goes down), while every resume-family
/// event does.
/// </summary>
public enum PowerBroadcastKind
{
    /// <summary>
    /// The system is about to suspend (<c>PBT_APMSUSPEND</c>, 0x4 on Windows).
    /// Observed but <b>not</b> surfaced as a resume — re-detection happens on resume.
    /// </summary>
    Suspending,

    /// <summary>
    /// The system resumed after a critical suspension
    /// (<c>PBT_APMRESUMECRITICAL</c>, 0x6 on Windows).
    /// </summary>
    ResumeCritical,

    /// <summary>
    /// The system resumed from a low-power state after user input such as a key press
    /// (<c>PBT_APMRESUMESUSPEND</c>, 0x7 on Windows). The OS sends this after
    /// <see cref="ResumeAutomatic"/> when the resume was user-triggered.
    /// </summary>
    ResumeSuspend,

    /// <summary>
    /// The system resumed automatically from a low-power state
    /// (<c>PBT_APMRESUMEAUTOMATIC</c>, 0x12 on Windows). Per the Windows documentation
    /// this message is sent <b>every time</b> the system resumes — the primary resume
    /// signal VELOCIX reacts to.
    /// </summary>
    ResumeAutomatic,

    /// <summary>
    /// A registered power setting changed
    /// (<c>PBT_POWERSETTINGCHANGE</c>, 0x8013 on Windows). VELOCIX registers the
    /// console display state, which re-initialises on resume; the change is treated as
    /// a resume-family trigger (see docs/adr/0016 for the accepted trade-off).
    /// </summary>
    PowerSettingChanged,
}
