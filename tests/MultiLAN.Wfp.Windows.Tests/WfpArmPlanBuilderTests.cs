using MultiLAN.Core.Wfp;
using MultiLAN.Wfp.Windows;
using Xunit;

namespace MultiLAN.Wfp.Windows.Tests;

public sealed class WfpArmPlanBuilderTests
{
    private static WfpEngineStartContext Context(
        string redirectAddress = "127.0.0.1",
        int redirectPort = 28080,
        bool enableIpv6 = false,
        int? contractVersion = null,
        params string[] targetPaths)
    {
        if (targetPaths.Length == 0)
            targetPaths = new[] { @"C:\Program Files\VELOCIX\app.exe" };

        var options = new WfpRedirectOptions
        {
            RedirectAddress = redirectAddress,
            RedirectPort = redirectPort,
            TargetProcessPaths = new HashSet<string>(targetPaths, StringComparer.OrdinalIgnoreCase),
            EnableIpv6 = enableIpv6,
        };

        return contractVersion is { } v
            ? new WfpEngineStartContext { RedirectOptions = options, ContractVersion = v }
            : new WfpEngineStartContext { RedirectOptions = options };
    }

    [Fact]
    public void Build_valid_ipv4_default_produces_v4_plan()
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context());

        Assert.True(result.Succeeded);
        WfpArmPlan plan = result.Plan!;
        Assert.Equal(WfpDriverContract.Version, plan.ContractVersion);
        Assert.Equal(WfpLayer.AleConnectRedirectV4, plan.Layer);
        Assert.False(plan.IsIpv6);
        Assert.Equal(WfpObjectIdentity.CalloutConnectRedirectV4, plan.Callout.Key);
        Assert.Equal(WfpLayer.AleConnectRedirectV4, plan.Callout.Layer);
        Assert.Equal("127.0.0.1", plan.RedirectEndpoint.Address);
        Assert.Equal(28080, plan.RedirectEndpoint.Port);
        Assert.Equal(WfpLayer.AleConnectRedirectV4, plan.RedirectEndpoint.Family);
    }

    [Fact]
    public void Build_identity_matches_well_known_constants()
    {
        WfpArmPlan plan = WfpArmPlanBuilder.Build(Context()).Plan!;

        Assert.Equal(WfpObjectIdentity.Provider, plan.Provider.Key);
        Assert.Equal(WfpObjectIdentity.SubLayer, plan.SubLayer.Key);
        Assert.Equal(WfpObjectIdentity.Provider, plan.SubLayer.ProviderKey);
        Assert.Equal(WfpObjectIdentity.SubLayerWeight, plan.SubLayer.Weight);
        Assert.Equal(WfpObjectIdentity.Provider, plan.Callout.ProviderKey);
    }

    [Fact]
    public void Build_one_filter_per_target_process_each_matching_app_id()
    {
        string[] paths = { @"C:\a\one.exe", @"C:\b\two.exe", @"C:\c\three.exe" };
        WfpArmPlan plan = WfpArmPlanBuilder.Build(Context(targetPaths: paths)).Plan!;

        Assert.Equal(paths.Length, plan.Filters.Count);
        foreach (WfpFilterSpec filter in plan.Filters)
        {
            Assert.Equal(WfpLayer.AleConnectRedirectV4, filter.Layer);
            Assert.Equal(WfpFilterAction.CalloutTerminating, filter.Action);
            Assert.Equal(WfpObjectIdentity.SubLayer, filter.SubLayerKey);
            Assert.Equal(WfpObjectIdentity.CalloutConnectRedirectV4, filter.CalloutKey);
            WfpFilterCondition condition = Assert.Single(filter.Conditions);
            Assert.Equal(WfpConditionField.AleAppId, condition.Field);
            Assert.Equal(WfpMatchType.Equal, condition.MatchType);
        }

        IEnumerable<string> conditionValues = plan.Filters.Select(f => f.Conditions[0].Value);
        Assert.Equal(paths.OrderBy(p => p), conditionValues.OrderBy(p => p));
    }

    [Fact]
    public void Build_rejects_contract_version_mismatch()
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(contractVersion: WfpDriverContract.Version + 1));

        Assert.False(result.Succeeded);
        Assert.StartsWith("contract-version-mismatch", result.FailureReason);
        Assert.Null(result.Plan);
    }

    [Fact]
    public void Build_rejects_missing_redirect_options()
    {
        // `required` does not protect runtime input (deserialization/IPC can still deliver null): a
        // missing options object must be rejected with a machine-readable reason, never a
        // NullReferenceException, so the static-check API contract holds on its own.
        var context = new WfpEngineStartContext { RedirectOptions = null! };

        WfpArmPlanResult result = WfpArmPlanBuilder.Build(context);

        Assert.False(result.Succeeded);
        Assert.Equal("redirect-options-missing", result.FailureReason);
        Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_rejects_invalid_redirect_address(string address)
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(redirectAddress: address));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid-redirect-address", result.FailureReason);
    }

    [Theory]
    [InlineData(1023)]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void Build_rejects_redirect_port_out_of_range(int port)
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(redirectPort: port));

        Assert.False(result.Succeeded);
        Assert.Equal("redirect-port-out-of-range", result.FailureReason);
    }

    [Fact]
    public void Build_rejects_empty_target_processes()
    {
        var options = new WfpRedirectOptions
        {
            RedirectAddress = "127.0.0.1",
            RedirectPort = 28080,
            TargetProcessPaths = new HashSet<string>(),
            EnableIpv6 = false,
        };
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(new WfpEngineStartContext { RedirectOptions = options });

        Assert.False(result.Succeeded);
        Assert.Equal("no-target-processes", result.FailureReason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_rejects_blank_target_path(string blank)
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(targetPaths: new[] { @"C:\ok.exe", blank }));

        Assert.False(result.Succeeded);
        Assert.Equal("target-process-path-blank", result.FailureReason);
    }

    [Fact]
    public void Build_rejects_target_path_longer_than_contract_max()
    {
        string tooLong = @"C:\" + new string('a', WfpDriverContract.MaxPathLength) + ".exe";
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(targetPaths: new[] { tooLong }));

        Assert.False(result.Succeeded);
        Assert.Equal("target-process-path-too-long", result.FailureReason);
    }

    [Fact]
    public void Build_ipv6_redirect_with_ipv6_enabled_produces_v6_plan()
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(redirectAddress: "::1", enableIpv6: true));

        Assert.True(result.Succeeded);
        WfpArmPlan plan = result.Plan!;
        Assert.True(plan.IsIpv6);
        Assert.Equal(WfpLayer.AleConnectRedirectV6, plan.Layer);
        Assert.Equal(WfpObjectIdentity.CalloutConnectRedirectV6, plan.Callout.Key);
        Assert.All(plan.Filters, f => Assert.Equal(WfpLayer.AleConnectRedirectV6, f.Layer));
    }

    [Fact]
    public void Build_ipv6_redirect_without_ipv6_enabled_is_rejected()
    {
        WfpArmPlanResult result = WfpArmPlanBuilder.Build(Context(redirectAddress: "::1", enableIpv6: false));

        Assert.False(result.Succeeded);
        Assert.Equal("redirect-ipv6-requires-ipv6-enabled", result.FailureReason);
    }

    [Fact]
    public void Build_ipv4_redirect_arms_only_v4_even_when_ipv6_enabled()
    {
        // Default IPv6 bypass: with an IPv4 redirect endpoint, IPv6 flows bypass by policy, so only the
        // V4 family is armed regardless of EnableIpv6.
        WfpArmPlan plan = WfpArmPlanBuilder.Build(Context(enableIpv6: true)).Plan!;

        Assert.False(plan.IsIpv6);
        Assert.Equal(WfpLayer.AleConnectRedirectV4, plan.Layer);
        Assert.Equal(WfpObjectIdentity.CalloutConnectRedirectV4, plan.Callout.Key);
    }

    [Fact]
    public void Build_throws_only_for_null_context()
    {
        Assert.Throws<ArgumentNullException>(() => WfpArmPlanBuilder.Build(null!));
    }
}
