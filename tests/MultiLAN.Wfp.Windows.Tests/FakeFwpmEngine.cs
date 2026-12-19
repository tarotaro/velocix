using MultiLAN.Wfp.Windows;

namespace MultiLAN.Wfp.Windows.Tests;

/// <summary>
/// A recording <see cref="IWfpFwpmEngine"/> that hands out a single <see cref="RecordingFwpmSession"/>, so
/// the arm/teardown orchestration (transaction, add ordering, rollback, teardown) is exercised off-Windows
/// with no P/Invoke.
/// </summary>
internal sealed class RecordingFwpmEngine : IWfpFwpmEngine
{
    public RecordingFwpmEngine(RecordingFwpmSession? session = null)
    {
        Session = session ?? new RecordingFwpmSession();
    }

    public RecordingFwpmSession Session { get; }

    public int OpenCount { get; private set; }

    /// <summary>When set, <see cref="OpenDynamicSession"/> throws it (e.g. engine-open failure).</summary>
    public Exception? ThrowOnOpen { get; init; }

    public IWfpFwpmSession OpenDynamicSession()
    {
        OpenCount++;
        if (ThrowOnOpen is not null)
            throw ThrowOnOpen;
        return Session;
    }
}

/// <summary>
/// A fully controllable <see cref="IWfpFwpmSession"/>. It records every call as an ordered label and can be
/// configured to throw at a chosen step (to prove rollback) or on dispose (to prove the StopFailed path).
/// </summary>
internal sealed class RecordingFwpmSession : IWfpFwpmSession
{
    /// <summary>Operation labels in call order, e.g. <c>begin</c>, <c>provider</c>, <c>filter:C:\a.exe</c>.</summary>
    public List<string> Operations { get; } = new();

    /// <summary>Exact operation label to throw on (e.g. <c>callout</c> or <c>filter:C:\a.exe</c>).</summary>
    public string? ThrowOn { get; init; }

    /// <summary>The FWPM error code the thrown <see cref="WfpInteropException"/> carries.</summary>
    public uint ThrowErrorCode { get; init; } = 0x80320035;

    /// <summary>When true, every <see cref="Dispose"/> throws (unconfirmed teardown → StopFailed upstream).</summary>
    public bool ThrowOnDispose { get; init; }

    /// <summary>
    /// Number of leading <see cref="Dispose"/> calls that throw before one succeeds — models a close that
    /// fails then recovers on retry. <c>0</c> (with <see cref="ThrowOnDispose"/> false) means close always
    /// succeeds.
    /// </summary>
    public int DisposeFailures { get; init; }

    public int DisposeCount { get; private set; }

    public bool Committed => Operations.Contains("commit") && !Operations.Contains("abort");

    private void Step(string op)
    {
        Operations.Add(op);
        if (op == ThrowOn)
            throw new WfpInteropException(op, ThrowErrorCode);
    }

    public void BeginTransaction() => Step("begin");

    public void CommitTransaction() => Step("commit");

    public void AbortTransaction() => Step("abort");

    public void AddProvider(WfpProviderSpec provider) => Step("provider");

    public void AddSubLayer(WfpSubLayerSpec subLayer) => Step("sublayer");

    public void AddCallout(WfpCalloutSpec callout) => Step("callout");

    public void AddFilter(WfpFilterSpec filter) => Step($"filter:{filter.Conditions[0].Value}");

    public void Dispose()
    {
        DisposeCount++;
        Operations.Add("dispose");
        if (ThrowOnDispose || DisposeCount <= DisposeFailures)
            throw new WfpInteropException("FwpmEngineClose0", 0x00000005);
    }
}
