using System.Text.Json;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Ipc;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class AppRouteRuleTests
{
    private const string App = @"C:\Program Files\App\app.exe";

    [Theory]
    [InlineData(App, App)]
    [InlineData("  \"C:\\a b\\x.EXE\" ", @"C:\a b\x.EXE")]
    [InlineData("C:/tools/x.exe", @"C:\tools\x.exe")]
    [InlineData(@"D:\アプリ\x.exe", @"D:\アプリ\x.exe")]
    [InlineData("x.exe", null)]
    [InlineData(@"\\server\share\x.exe", null)]
    [InlineData(@"C:x.exe", null)]
    [InlineData(@"C:\a\..\x.exe", null)]
    [InlineData(@"C:\a\\x.exe", null)]
    [InlineData(@"C:\a*\x.exe", null)]
    [InlineData("C:\\a\n\\x.exe", null)]
    [InlineData(@"C:\x.dll", null)]
    [InlineData(@"C:\.exe", null)]
    [InlineData(@"C:\", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExecutablePath_IsNormalizedOrRejected(string? input, string? expected)
        => Assert.Equal(expected, AppRouteRule.NormalizePath(input));

    [Theory]
    [InlineData(AppRouteMode.Auto, null, AppRouteOutcome.Distributed)]
    [InlineData(AppRouteMode.Excluded, null, AppRouteOutcome.WindowsRouting)]
    [InlineData(AppRouteMode.SpecificNic, "LAN 1", AppRouteOutcome.Pinned)]
    [InlineData(AppRouteMode.SpecificNic, "lan 1", AppRouteOutcome.Pinned)]
    [InlineData(AppRouteMode.SpecificNic, "LAN 9", AppRouteOutcome.WindowsRoutingNicUnavailable)]
    public void Rule_FailsOpenToWindowsRouting_WhenItsNicIsUnavailable(AppRouteMode mode, string? nic, AppRouteOutcome expected)
        => Assert.Equal(expected, AppRouteResolver.Resolve(new AppRouteRule(App, mode, nic), new[] { "LAN 1", "LAN 2" }));

    [Fact]
    public void Normalize_NeedsANicOnlyForSpecificNic()
    {
        Assert.Null(AppRouteRule.Normalize(null));
        Assert.Null(AppRouteRule.Normalize(new AppRouteRule(App, AppRouteMode.SpecificNic)));
        Assert.Null(AppRouteRule.Normalize(new AppRouteRule(App, AppRouteMode.SpecificNic, "a\nb")));
        Assert.Null(AppRouteRule.Normalize(new AppRouteRule(App, (AppRouteMode)99)));
        Assert.Equal(new AppRouteRule(App, AppRouteMode.Excluded), AppRouteRule.Normalize(new AppRouteRule(App, AppRouteMode.Excluded, "LAN 1")));
    }

    [Fact]
    public void Revision_DependsOnContentOnly()
    {
        AppRouteRule[] Rules(AppRouteMode mode) => new[] { new AppRouteRule(App, mode) };
        Assert.Equal(AppRouteRevision.Of(Rules(AppRouteMode.Auto)), AppRouteRevision.Of(Rules(AppRouteMode.Auto)));
        Assert.NotEqual(AppRouteRevision.Of(Rules(AppRouteMode.Auto)), AppRouteRevision.Of(Rules(AppRouteMode.Excluded)));
        Assert.NotEqual(AppRouteRevision.Of(Rules(AppRouteMode.Auto)), AppRouteRevision.Of(Array.Empty<AppRouteRule>()));
    }

    [Fact]
    public void Rule_TravelsWithReadableModeNames()
    {
        var rule = new AppRouteRule(App, AppRouteMode.SpecificNic, "イーサネット 2");
        string json = JsonSerializer.Serialize(rule, IpcJson.Options);
        Assert.Contains("\"mode\":\"SpecificNic\"", json);
        Assert.Equal(rule, JsonSerializer.Deserialize<AppRouteRule>(json, IpcJson.Options));
    }

    [Fact]
    public void OnlySettingTheRules_IsAWrite()
    {
        Assert.True(IpcMethods.IsKnown(IpcMethods.AppRules) && IpcMethods.IsKnown(IpcMethods.AppRulesSet));
        Assert.False(IpcMethods.IsWrite(IpcMethods.AppRules));
        Assert.True(IpcMethods.IsWrite(IpcMethods.AppRulesSet));
    }
}
