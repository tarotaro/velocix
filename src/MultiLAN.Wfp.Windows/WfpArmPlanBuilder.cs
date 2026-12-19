using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Wfp;

namespace MultiLAN.Wfp.Windows;

/// <summary>Outcome of a static arm-plan build: a valid plan, or a short machine-readable failure reason.</summary>
public sealed record WfpArmPlanResult
{
    public required bool Succeeded { get; init; }
    public WfpArmPlan? Plan { get; init; }

    /// <summary>Short, machine-readable reason when <see cref="Succeeded"/> is false (never a payload).</summary>
    public string? FailureReason { get; init; }

    public static WfpArmPlanResult Ok(WfpArmPlan plan) => new() { Succeeded = true, Plan = plan };
    public static WfpArmPlanResult Fail(string reason) => new() { Succeeded = false, FailureReason = reason };
}

/// <summary>
/// Turns a <see cref="WfpEngineStartContext"/> into a statically-validated <see cref="WfpArmPlan"/>. This is
/// the VELO-43 "static contract check": it proves the service's arm request is well-formed and internally
/// consistent before any WFP object is ever created, and rejects every malformed or contradictory request
/// with a precise reason instead of attempting to arm.
/// </summary>
/// <remarks>
/// <para>
/// Pure, side-effect-free, and platform-neutral — no P/Invoke, no WFP engine handle, no filesystem or
/// network I/O — so the whole contract surface is unit-testable on any OS as well as on Windows CI. It
/// builds a description of filters; it never installs them (that is the G3 gate, docs/adr/0012).
/// </para>
/// <para>
/// The plan mirrors the existing <c>WfpRedirectPolicy</c> boundary exactly: only configured target process
/// paths are eligible, and only the redirect endpoint's own address family is armed. IPv6 is armed only
/// when the redirect endpoint is itself IPv6 <em>and</em> IPv6 is explicitly enabled; otherwise IPv6 flows
/// bypass (default IPv6 bypass). The fine-grained loopback/proxy/DNS/DHCP/ARP/ND/LAN/VPN·Tailscale
/// exclusions are enforced inside the callout by the policy at classify time, not as filters.
/// </para>
/// </remarks>
public static class WfpArmPlanBuilder
{
    public static WfpArmPlanResult Build(WfpEngineStartContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.ContractVersion != WfpDriverContract.Version)
            return WfpArmPlanResult.Fail(
                $"contract-version-mismatch:service={WfpDriverContract.Version},caller={context.ContractVersion}");

        // `required` only guards the object initializer, not runtime input (deserialization, IPC), so a
        // missing options object must be rejected with a machine-readable reason like any other malformed
        // request — never a NullReferenceException.
        WfpRedirectOptions? options = context.RedirectOptions;
        if (options is null)
            return WfpArmPlanResult.Fail("redirect-options-missing");

        if (string.IsNullOrWhiteSpace(options.RedirectAddress) ||
            !IPAddress.TryParse(options.RedirectAddress, out IPAddress? redirectIp))
            return WfpArmPlanResult.Fail("invalid-redirect-address");

        if (options.RedirectPort is < 1024 or > 65535)
            return WfpArmPlanResult.Fail("redirect-port-out-of-range");

        // The single active family is the redirect endpoint's own family: policy bypasses any flow whose
        // family does not match the redirect endpoint, so only that family is ever armed.
        bool redirectIsIpv6 = redirectIp.AddressFamily == AddressFamily.InterNetworkV6;

        // IPv6 is armed only when explicitly enabled. An IPv6 redirect endpoint with IPv6 disabled would
        // arm a family the policy bypasses outright (nothing could ever be redirected): reject it rather
        // than install a callout that can never fire.
        if (redirectIsIpv6 && !options.EnableIpv6)
            return WfpArmPlanResult.Fail("redirect-ipv6-requires-ipv6-enabled");

        if (options.TargetProcessPaths is null || options.TargetProcessPaths.Count == 0)
            return WfpArmPlanResult.Fail("no-target-processes");

        var conditions = new List<WfpFilterCondition>(options.TargetProcessPaths.Count);
        foreach (string path in options.TargetProcessPaths)
        {
            if (string.IsNullOrWhiteSpace(path))
                return WfpArmPlanResult.Fail("target-process-path-blank");
            if (path.Length > WfpDriverContract.MaxPathLength)
                return WfpArmPlanResult.Fail("target-process-path-too-long");
        }

        WfpLayer layer = redirectIsIpv6 ? WfpLayer.AleConnectRedirectV6 : WfpLayer.AleConnectRedirectV4;
        Guid calloutKey = WfpObjectIdentity.CalloutFor(layer);

        var provider = new WfpProviderSpec
        {
            Key = WfpObjectIdentity.Provider,
            Name = WfpObjectIdentity.ProviderName,
            Description = WfpObjectIdentity.ProviderDescription,
        };

        var subLayer = new WfpSubLayerSpec
        {
            Key = WfpObjectIdentity.SubLayer,
            ProviderKey = WfpObjectIdentity.Provider,
            Name = WfpObjectIdentity.SubLayerName,
            Description = WfpObjectIdentity.SubLayerDescription,
            Weight = WfpObjectIdentity.SubLayerWeight,
        };

        var callout = new WfpCalloutSpec
        {
            Key = calloutKey,
            ProviderKey = WfpObjectIdentity.Provider,
            Layer = layer,
            Name = layer == WfpLayer.AleConnectRedirectV6
                ? "VELOCIX ALE connect-redirect callout (IPv6)"
                : "VELOCIX ALE connect-redirect callout (IPv4)",
        };

        // One filter per target process, each matching that image path and handing the flow to the callout.
        var filters = new List<WfpFilterSpec>(options.TargetProcessPaths.Count);
        foreach (string path in options.TargetProcessPaths)
        {
            filters.Add(new WfpFilterSpec
            {
                ProviderKey = WfpObjectIdentity.Provider,
                SubLayerKey = WfpObjectIdentity.SubLayer,
                CalloutKey = calloutKey,
                Layer = layer,
                Name = $"VELOCIX redirect filter: {path}",
                Action = WfpFilterAction.CalloutTerminating,
                Conditions = new List<WfpFilterCondition>
                {
                    new()
                    {
                        Field = WfpConditionField.AleAppId,
                        MatchType = WfpMatchType.Equal,
                        Value = path,
                    },
                },
            });
        }

        var plan = new WfpArmPlan
        {
            ContractVersion = context.ContractVersion,
            Provider = provider,
            SubLayer = subLayer,
            Callout = callout,
            Filters = filters,
            RedirectEndpoint = new WfpRedirectEndpoint
            {
                Address = redirectIp.ToString(),
                Port = options.RedirectPort,
                Family = layer,
            },
        };

        return WfpArmPlanResult.Ok(plan);
    }
}
