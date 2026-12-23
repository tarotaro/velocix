namespace MultiLAN.Core.Detection;

/// <summary>Outcome of one native call on the power-notification registration path.</summary>
public enum PowerNotificationRegistrationStatus
{
    /// <summary>Never called: an earlier step failed, or the pump has not got there yet.</summary>
    NotAttempted = 0,

    /// <summary>The native call succeeded. Says nothing about whether the OS will deliver messages.</summary>
    Succeeded,

    /// <summary>The native call failed (or threw).</summary>
    Failed,
}

/// <summary>
/// Structured outcome of one native call on the power-notification path (VELO-90). It holds
/// only values that are safe to log: a fixed API name, a status, the numeric Win32 error and
/// an exception <b>type</b> name — never an exception message, handle, path or payload.
/// </summary>
/// <param name="Api">The native API name (one of <see cref="PowerNotificationApis"/>).</param>
/// <param name="Status">What happened.</param>
/// <param name="Win32Error">The Win32 error code of a failed call; null when there is none.</param>
/// <param name="ExceptionType">The exception type name when the call threw; otherwise null.</param>
public sealed record PowerNotificationRegistrationResult(
    string Api,
    PowerNotificationRegistrationStatus Status,
    int? Win32Error = null,
    string? ExceptionType = null);

/// <summary>The API names used in <see cref="PowerNotificationRegistrationResult.Api"/>.</summary>
public static class PowerNotificationApis
{
    /// <summary>Prerequisite: the class of the message-only window.</summary>
    public const string RegisterWindowClass = "RegisterClassExW";

    /// <summary>Prerequisite: the message-only window.</summary>
    public const string CreateWindow = "CreateWindowExW";

    /// <summary>The suspend/resume notification family (the primary resume mechanism).</summary>
    public const string SuspendResume = "RegisterSuspendResumeNotification";

    /// <summary>Power-setting changes (console display state).</summary>
    public const string PowerSetting = "RegisterPowerSettingNotification";

    /// <summary>The message loop; listed only when it failed.</summary>
    public const string MessageLoop = "GetMessageW";
}
