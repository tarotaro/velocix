namespace MultiLAN.Core.Wfp;

/// <summary>What the coordinator did with one classified flow, plus the driver request when redirecting.</summary>
public sealed record WfpFlowHandling
{
    public required WfpRedirectDecision Decision { get; init; }

    /// <summary>The key under which the original destination was retained (redirect only; else null).</summary>
    public WfpFlowKey? RetainedKey { get; init; }

    /// <summary>The fail-open request to hand to the driver/callout (redirect only; else null).</summary>
    public WfpRedirectRequest? DriverRequest { get; init; }

    public bool IsRedirect => Decision.Action == WfpRedirectAction.Redirect;
}

/// <summary>
/// Connects the three existing WFP seams into one service-side entry point: it classifies a flow with
/// <see cref="WfpRedirectPolicy"/>, retains the original destination in <see cref="WfpFlowRedirectTable"/>
/// when redirecting, and produces the versioned, fail-open <see cref="WfpRedirectRequest"/> for the
/// driver. It also applies the driver's <see cref="WfpRedirectResponse"/> and answers the proxy's
/// "what was this connection originally for?" query.
/// </summary>
/// <remarks>
/// Pure, cross-platform, no I/O — the bridge the scaffold adds between the policy seam (VELO-32/33) and
/// a future WFP callout. Every path fails open: a non-target or excluded flow retains nothing; a driver
/// response that is not an accepted, version-matched redirect drops the record so the proxy sees no
/// redirect and uses ordinary routing (ADR 0012).
/// </remarks>
public sealed class WfpRedirectCoordinator
{
    private readonly WfpRedirectPolicy _policy;
    private readonly WfpFlowRedirectTable _table;

    public WfpRedirectCoordinator(WfpRedirectPolicy policy, WfpFlowRedirectTable table)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _table = table ?? throw new ArgumentNullException(nameof(table));
    }

    /// <summary>
    /// Classifies <paramref name="flow"/>. On a redirect decision the original destination is retained
    /// and a driver request is produced; on a bypass decision nothing is retained.
    /// </summary>
    public WfpFlowHandling Handle(WfpFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        WfpRedirectDecision decision = _policy.Decide(flow);
        if (decision.Action != WfpRedirectAction.Redirect)
            return new WfpFlowHandling { Decision = decision };

        WfpFlowKey key = WfpFlowKey.From(flow);
        Guid flowId = Guid.NewGuid();
        _table.Register(key, flowId, new WfpOriginalDestination { Address = decision.OriginalAddress, Port = decision.OriginalPort });

        var request = new WfpRedirectRequest
        {
            FlowId = flowId,
            OriginalAddress = decision.OriginalAddress,
            OriginalPort = decision.OriginalPort,
            RedirectAddress = decision.RedirectAddress!,
            RedirectPort = decision.RedirectPort!.Value,
        };

        return new WfpFlowHandling { Decision = decision, RetainedKey = key, DriverRequest = request };
    }

    /// <summary>
    /// Applies the driver's response for a handled flow. Returns <c>true</c> only when the redirect
    /// remains in effect — i.e. the response <b>correlates to the request this flow issued</b> (its
    /// <see cref="WfpRedirectResponse.FlowId"/> equals the id handed to the driver for
    /// <paramref name="key"/>) and is accepted, non-fail-open, and version-matched.
    /// <para>
    /// Otherwise it returns <c>false</c>, but the retained record is handled by correlation:
    /// </para>
    /// <list type="bullet">
    /// <item>A response whose flow id MATCHES this flow but is rejected, fail-open, or version-mismatched
    /// drops the retained record, so the proxy falls back to ordinary Windows routing.</item>
    /// <item>A response for an unknown flow, or whose flow id does NOT match, is ignored: the retained
    /// record is <b>kept</b> so a stale or wrong response for one flow can never cancel another flow's
    /// live redirect. Such a record is still cleaned up through its own lifecycle (resolve or TTL).</item>
    /// </list>
    /// </summary>
    public bool ApplyDriverResponse(WfpFlowKey key, WfpRedirectResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        // Correlate first: a response that does not match the id we issued for this flow (stale,
        // spoofed, or for an unknown/expired flow) must never affect routing.
        Guid? issued = _table.GetFlowId(key);
        bool honoured = issued is { } expected
            && response.FlowId == expected
            && response.Accepted
            && !response.FailOpen
            && response.ContractVersion == WfpDriverContract.Version;

        if (!honoured)
        {
            // Only drop the record when the response actually claimed THIS flow's id. A mismatched or
            // unknown id is ignored outright, so a wrong response for one flow cannot cancel another's
            // live redirect; the targeted flow is still consumed/expired through its own lifecycle.
            if (issued is { } current && response.FlowId == current)
                _table.Remove(key);
            return false;
        }

        return true;
    }

    /// <summary>
    /// The proxy's lookup: the original destination to dial for a redirected connection, or null when
    /// no redirect is retained for this flow (fail open → use normal routing). Consumes the record.
    /// </summary>
    public WfpOriginalDestination? ResolveOriginalDestination(WfpFlowKey key) => _table.Resolve(key);
}
