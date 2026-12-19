namespace MultiLAN.Wfp.Windows;

/// <summary>
/// Opens a FWPM user-mode session so the redirect can be armed. The production implementation
/// (<see cref="FwpmNativeEngine"/>) opens a <b>dynamic</b> WFP engine session
/// (<c>FwpmEngineOpen0</c> with <c>FWPM_SESSION_FLAG_DYNAMIC</c>): every provider/sublayer/callout/filter
/// a dynamic session adds is removed automatically when the session handle closes or the hosting process
/// exits, which is the fail-open guarantee the lifecycle depends on. The interface is a test seam so the
/// arm/teardown orchestration — transaction, add ordering, rollback, teardown, and error classification —
/// is unit-testable off-Windows with no P/Invoke.
/// </summary>
public interface IWfpFwpmEngine
{
    /// <summary>
    /// Opens a dynamic FWPM session and returns a handle to it. Throws <see cref="WfpInteropException"/>
    /// (or an unsupported-environment exception) when the engine cannot be opened; the caller treats that
    /// as a fail-open "cannot arm" condition rather than a crash.
    /// </summary>
    IWfpFwpmSession OpenDynamicSession();
}

/// <summary>
/// A single FWPM user-mode session: one WFP transaction's worth of object registration plus teardown by
/// closing the handle. Each method maps 1:1 onto a FWPM user-mode API call, so the orchestration
/// (<c>FwpmTransactionBegin0</c>/<c>Commit0</c>/<c>Abort0</c>, add ordering, rollback on any failure, and
/// handle close on teardown) lives in managed code where it is testable, while only the raw calls are
/// Windows-only P/Invoke. Every method throws <see cref="WfpInteropException"/> on a FWPM error.
/// </summary>
public interface IWfpFwpmSession : IDisposable
{
    /// <summary><c>FwpmTransactionBegin0</c>. All subsequent adds are staged until commit.</summary>
    void BeginTransaction();

    /// <summary><c>FwpmTransactionCommit0</c>. Makes every staged add live as one unit.</summary>
    void CommitTransaction();

    /// <summary><c>FwpmTransactionAbort0</c>. Discards every staged add so no partial set remains.</summary>
    void AbortTransaction();

    /// <summary><c>FwpmProviderAdd0</c> for the VELOCIX provider.</summary>
    void AddProvider(WfpProviderSpec provider);

    /// <summary><c>FwpmSubLayerAdd0</c> for the VELOCIX sublayer.</summary>
    void AddSubLayer(WfpSubLayerSpec subLayer);

    /// <summary><c>FwpmCalloutAdd0</c> for the active-family ALE connect-redirect callout.</summary>
    void AddCallout(WfpCalloutSpec callout);

    /// <summary>
    /// <c>FwpmFilterAdd0</c> for one target process. The target image path is converted to a native
    /// app-ID blob (<c>FwpmGetAppIdFromFileName0</c>) for the <c>FWPM_CONDITION_ALE_APP_ID</c> match.
    /// </summary>
    void AddFilter(WfpFilterSpec filter);
}
