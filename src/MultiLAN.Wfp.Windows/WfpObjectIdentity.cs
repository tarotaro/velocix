namespace MultiLAN.Wfp.Windows;

/// <summary>
/// The stable identity of every VELOCIX WFP object a future signed callout registers. These GUIDs and
/// names are a durable contract: a real implementation adds its provider/sublayer/callouts/filters under
/// exactly these keys and removes only those, never touching other WFP state. Changing a value here would
/// orphan objects a prior build installed, so they are fixed.
/// </summary>
/// <remarks>
/// This is pure managed data — no P/Invoke, no WFP engine handle, no Windows runtime dependency. It
/// describes <em>what</em> a callout must register; it does not register anything. All real
/// <c>FwpmProviderAdd</c>/<c>FwpmSubLayerAdd</c>/<c>FwpmCalloutAdd</c>/<c>FwpmFilterAdd</c> calls remain the
/// unimplemented, administrator-approved G3 gate (docs/adr/0012).
/// </remarks>
public static class WfpObjectIdentity
{
    /// <summary>VELOCIX WFP provider key (<c>FWPM_PROVIDER</c>).</summary>
    public static readonly Guid Provider = new("eab11870-3b1e-4834-bc91-627b72695d8a");

    /// <summary>VELOCIX redirect sublayer key (<c>FWPM_SUBLAYER</c>).</summary>
    public static readonly Guid SubLayer = new("3eda5db2-94e6-4ce8-aa99-564a7a2566d9");

    /// <summary>ALE connect-redirect callout key for IPv4 (<c>FWPM_LAYER_ALE_CONNECT_REDIRECT_V4</c>).</summary>
    public static readonly Guid CalloutConnectRedirectV4 = new("428eaca9-8c0f-44f5-b7bb-eda20e22dd84");

    /// <summary>ALE connect-redirect callout key for IPv6 (<c>FWPM_LAYER_ALE_CONNECT_REDIRECT_V6</c>).</summary>
    public static readonly Guid CalloutConnectRedirectV6 = new("94ed5b9b-568e-46d7-8416-b44b5fb2da04");

    public const string ProviderName = "VELOCIX WFP Redirect Provider";
    public const string ProviderDescription = "VELOCIX multi-NIC transparent TCP redirect provider.";
    public const string SubLayerName = "VELOCIX WFP Redirect SubLayer";
    public const string SubLayerDescription = "VELOCIX ALE connect-redirect classification sublayer.";

    /// <summary>
    /// Sublayer weight. Chosen below the maximum so VELOCIX never classifies ahead of Windows' own
    /// security-critical sublayers, but high enough to see application connect attempts before ordinary
    /// permit filters. The real value is confirmed against live WFP ordering in the G3 gate.
    /// </summary>
    public const ushort SubLayerWeight = 0x8000;

    /// <summary>
    /// The callout key for a flow family. Only the redirect endpoint's own family is ever armed (the
    /// other family bypasses by policy), so exactly one of these is used per plan.
    /// </summary>
    public static Guid CalloutFor(WfpLayer layer) => layer switch
    {
        WfpLayer.AleConnectRedirectV4 => CalloutConnectRedirectV4,
        WfpLayer.AleConnectRedirectV6 => CalloutConnectRedirectV6,
        _ => throw new ArgumentOutOfRangeException(nameof(layer), layer, "Unknown WFP layer."),
    };
}
