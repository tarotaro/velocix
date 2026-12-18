namespace MultiLAN.Wfp.Windows;

/// <summary>The WFP sublayer-bound filter layer a filter/callout attaches to.</summary>
public enum WfpLayer
{
    /// <summary><c>FWPM_LAYER_ALE_CONNECT_REDIRECT_V4</c>.</summary>
    AleConnectRedirectV4,

    /// <summary><c>FWPM_LAYER_ALE_CONNECT_REDIRECT_V6</c>.</summary>
    AleConnectRedirectV6,
}

/// <summary>The action a filter takes on a match. VELOCIX always hands the flow to its callout.</summary>
public enum WfpFilterAction
{
    /// <summary><c>FWP_ACTION_CALLOUT_TERMINATING</c> — invoke the VELOCIX callout to decide/redirect.</summary>
    CalloutTerminating,
}

/// <summary>The WFP condition field a filter matches on.</summary>
public enum WfpConditionField
{
    /// <summary><c>FWPM_CONDITION_ALE_APP_ID</c> — the connecting application's image path.</summary>
    AleAppId,
}

/// <summary>The match operator for a condition.</summary>
public enum WfpMatchType
{
    /// <summary><c>FWP_MATCH_EQUAL</c>.</summary>
    Equal,
}

/// <summary>A single filter match condition (pure data; no WFP blob is built here).</summary>
public sealed record WfpFilterCondition
{
    public required WfpConditionField Field { get; init; }
    public required WfpMatchType MatchType { get; init; }

    /// <summary>The value to match — for <see cref="WfpConditionField.AleAppId"/>, a target process path.</summary>
    public required string Value { get; init; }
}

/// <summary>Declarative description of the VELOCIX provider a real callout registers.</summary>
public sealed record WfpProviderSpec
{
    public required Guid Key { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
}

/// <summary>Declarative description of the VELOCIX sublayer.</summary>
public sealed record WfpSubLayerSpec
{
    public required Guid Key { get; init; }
    public required Guid ProviderKey { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required ushort Weight { get; init; }
}

/// <summary>Declarative description of the ALE connect-redirect callout for one family.</summary>
public sealed record WfpCalloutSpec
{
    public required Guid Key { get; init; }
    public required Guid ProviderKey { get; init; }
    public required WfpLayer Layer { get; init; }
    public required string Name { get; init; }
}

/// <summary>
/// Declarative description of a single filter the callout must add — one per target process, scoped to the
/// active family and the VELOCIX sublayer, matching the application image path and handing the flow to the
/// VELOCIX callout. The fine-grained exclusions (loopback/proxy/DNS/DHCP/ARP/ND/LAN/VPN·Tailscale, IPv6)
/// are applied inside the callout at classify time by <c>WfpRedirectPolicy</c>, not as separate filters.
/// </summary>
public sealed record WfpFilterSpec
{
    public required Guid ProviderKey { get; init; }
    public required Guid SubLayerKey { get; init; }
    public required Guid CalloutKey { get; init; }
    public required WfpLayer Layer { get; init; }
    public required string Name { get; init; }
    public required WfpFilterAction Action { get; init; }
    public required IReadOnlyList<WfpFilterCondition> Conditions { get; init; }
}

/// <summary>The loopback endpoint the callout rewrites a redirected flow's destination to.</summary>
public sealed record WfpRedirectEndpoint
{
    public required string Address { get; init; }
    public required int Port { get; init; }
    public required WfpLayer Family { get; init; }
}

/// <summary>
/// The full, statically-validated description of what a signed VELOCIX callout would install to arm the
/// redirect: the provider, sublayer, the single active-family callout, and one filter per target process.
/// </summary>
/// <remarks>
/// A plan is a <em>contract artifact</em>, not an installation: holding a valid plan proves the service's
/// side of the arm request is well-formed and internally consistent (installability / static contract
/// check — the VELO-43 deliverable). Turning a plan into live <c>FwpmFilterAdd</c> calls inside a WFP
/// transaction, with a dynamic session so filters auto-remove on service exit, is the unimplemented G3
/// gate (docs/adr/0012). Only the redirect endpoint's own address family is armed; the other family
/// bypasses by policy, so exactly one callout and one layer appear in a plan.
/// </remarks>
public sealed record WfpArmPlan
{
    public required int ContractVersion { get; init; }
    public required WfpProviderSpec Provider { get; init; }
    public required WfpSubLayerSpec SubLayer { get; init; }
    public required WfpCalloutSpec Callout { get; init; }
    public required IReadOnlyList<WfpFilterSpec> Filters { get; init; }
    public required WfpRedirectEndpoint RedirectEndpoint { get; init; }

    /// <summary>The single family armed by this plan (the redirect endpoint's family).</summary>
    public WfpLayer Layer => RedirectEndpoint.Family;

    /// <summary>True when the armed family is IPv6 (requires <c>EnableIpv6</c>; IPv6 bypasses by default).</summary>
    public bool IsIpv6 => RedirectEndpoint.Family == WfpLayer.AleConnectRedirectV6;
}
