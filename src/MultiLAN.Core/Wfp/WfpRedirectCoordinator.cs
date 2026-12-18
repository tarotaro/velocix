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
        _table.Register(key, new WfpOriginalDestination { Address = decision.OriginalAddress, Port = decision.OriginalPort });

        var request = new WfpRedirectRequest
        {
            FlowId = Guid.NewGuid(),
            OriginalAddress = decision.OriginalAddress,
            OriginalPort = decision.OriginalPort,
            RedirectAddress = decision.RedirectAddress!,
            RedirectPort = decision.RedirectPort!.Value,
        };

        return new WfpFlowHandling { Decision = decision, RetainedKey = key, DriverRequest = request };
    }

    /// <summary>
    /// Applies the driver's response for a handled flow. The redirect only stands when the response is
    /// an accepted, version-matched redirect; anything else (rejected, fail-open, wrong contract
    /// version) drops the retained record so the proxy falls back to ordinary Windows routing.
    /// Returns true when the redirect remains in effect.
    /// </summary>
    public bool ApplyDriverResponse(WfpFlowKey key, WfpRedirectResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        bool honoured = response.Accepted
            && !response.FailOpen
            && response.ContractVersion == WfpDriverContract.Version;

        if (!honoured)
        {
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
