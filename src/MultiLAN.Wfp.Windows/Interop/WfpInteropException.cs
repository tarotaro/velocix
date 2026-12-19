namespace MultiLAN.Wfp.Windows;

/// <summary>
/// A FWPM user-mode API call returned a non-zero status. Carries the failing operation and the raw
/// Win32/HRESULT code so the arm orchestration can classify it into a short, machine-readable fail-open
/// reason. It never carries a payload, address, process path, or any other sensitive value.
/// </summary>
public sealed class WfpInteropException : Exception
{
    public WfpInteropException(string operation, uint errorCode)
        : base($"FWPM operation '{operation}' failed with 0x{errorCode:X8}.")
    {
        Operation = operation;
        ErrorCode = errorCode;
    }

    /// <summary>The FWPM API that failed, e.g. <c>FwpmEngineOpen0</c> or <c>FwpmFilterAdd0</c>.</summary>
    public string Operation { get; }

    /// <summary>The raw Win32 error / HRESULT the API returned (never a payload).</summary>
    public uint ErrorCode { get; }
}

/// <summary>
/// Turns an arm-time failure into the short, machine-readable reason the engine fails open with. Never
/// includes a payload, path, address, or stack text — only a category and, for an unclassified FWPM
/// error, the failing operation and raw code.
/// </summary>
internal static class WfpArmFailure
{
    // A small set of well-known codes the arm path can hit, mapped to stable reasons. Everything else
    // keeps its operation + raw code so an unexpected failure is still diagnosable without a payload.
    private const uint ErrorAccessDenied = 0x00000005; // ERROR_ACCESS_DENIED (not elevated / blocked)
    private const uint FwpAlreadyExists = 0x80320009;  // FWP_E_ALREADY_EXISTS (stale objects from a prior run)
    private const uint FwpCalloutNotFound = 0x80320001; // FWP_E_CALLOUT_NOT_FOUND (callout not registered)

    public static string Classify(Exception ex) => ex switch
    {
        WfpInteropException interop => interop.ErrorCode switch
        {
            ErrorAccessDenied => "wfp-access-denied",
            FwpAlreadyExists => "wfp-object-exists",
            FwpCalloutNotFound => "wfp-callout-not-found",
            _ => $"wfp-arm-failed:{interop.Operation}:0x{interop.ErrorCode:X8}",
        },
        PlatformNotSupportedException => "wfp-unsupported-platform",
        _ => $"wfp-arm-error:{ex.GetType().Name}",
    };
}
