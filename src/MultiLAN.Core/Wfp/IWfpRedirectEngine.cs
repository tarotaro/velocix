namespace MultiLAN.Core.Wfp;

/// <summary>
/// The platform side that actually installs and removes the redirect — on Windows, a WFP provider,
/// sublayer, ALE connect/bind-redirect callout and its filters (FwpmEngineOpen / FwpmProviderAdd /
/// FwpmSubLayerAdd / FwpmCalloutAdd / FwpmFilterAdd and their removal on stop).
/// </summary>
/// <remarks>
/// This interface is the seam that keeps all Windows-only WFP code out of the cross-platform core.
/// The managed Windows implementation lives in the isolated <c>MultiLAN.Wfp.Windows</c> project; the
/// pure lifecycle, decision, and retention logic in <c>MultiLAN.Core.Wfp</c> depends only on this
/// abstraction and is fully unit-tested on macOS/Linux with a fake engine. Implementations MUST be
/// fail-open: any failure to arm leaves ordinary Windows networking untouched (ADR 0012).
/// </remarks>
public interface IWfpRedirectEngine
{
    /// <summary>
    /// Arms the redirect: registers the provider/sublayer/callout/filters for the configured target
    /// processes and loopback redirect endpoint. Must be idempotent-safe to pair with <see cref="Stop"/>
    /// and must not throw for an expected "cannot arm" condition — it returns a failed result instead.
    /// </summary>
    WfpEngineStartResult Start(WfpEngineStartContext context);

    /// <summary>
    /// Removes everything <see cref="Start"/> installed and returns the system to ordinary routing.
    /// Must be safe to call when not started and safe to call more than once.
    /// </summary>
    void Stop();
}

/// <summary>What the engine needs to arm the redirect. Carries no secrets and no payload.</summary>
public sealed record WfpEngineStartContext
{
    public required WfpRedirectOptions RedirectOptions { get; init; }

    /// <summary>Contract version the service speaks; the engine/driver must agree (ADR 0012).</summary>
    public int ContractVersion { get; init; } = WfpDriverContract.Version;
}

/// <summary>Outcome of an arm attempt. A failed start is a normal, fail-open condition, never a crash.</summary>
public sealed record WfpEngineStartResult
{
    public required bool Armed { get; init; }

    /// <summary>Short machine-readable reason when <see cref="Armed"/> is false (never a payload).</summary>
    public string? FailureReason { get; init; }

    public static WfpEngineStartResult Success() => new() { Armed = true };
    public static WfpEngineStartResult Failure(string reason) => new() { Armed = false, FailureReason = reason };
}
