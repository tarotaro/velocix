using MultiLAN.SystemProxy;
using Xunit;

namespace MultiLAN.SystemProxy.Tests;

/// <summary>
/// VELO-54: credential masking and server-string building. The issue forbids recording
/// credentials, so every display/log path must mask ProxyServer userinfo.
/// </summary>
public sealed class SystemProxyTextTests
{
    [Theory]
    [InlineData("127.0.0.1:18080", "127.0.0.1:18080")]                       // no userinfo: unchanged
    [InlineData("user:pass@proxy.corp:8080", "***@proxy.corp:8080")]          // masked
    [InlineData("http=user:pass@p:8080;https=user:pass@p:8443", "http=***@p:8080;https=***@p:8443")]
    [InlineData("http=proxy:8080;socks=socks:1080", "http=proxy:8080;socks=socks:1080")]
    [InlineData("user:p@ss@host:8080", "***@host:8080")]                      // '@' in password: last '@' wins
    public void MaskProxyServer_MasksUserinfo_PreservingShape(string input, string expected)
        => Assert.Equal(expected, SystemProxyText.MaskProxyServer(input));

    [Fact]
    public void MaskProxyServer_NullAndEmpty_PassThrough()
    {
        Assert.Null(SystemProxyText.MaskProxyServer(null));
        Assert.Equal("", SystemProxyText.MaskProxyServer(""));
    }

    [Theory]
    [InlineData("http://user:pass@pac.corp/script.pac", "http://***@pac.corp/script.pac")]
    [InlineData("http://pac.corp/script.pac", "http://pac.corp/script.pac")]
    public void MaskUrlUserInfo_MasksUserinfo_KeepingSchemeAndPath(string input, string expected)
        => Assert.Equal(expected, SystemProxyText.MaskUrlUserInfo(input));

    [Fact]
    public void BuildServerString_IsLoopbackOnly()
        => Assert.Equal("127.0.0.1:18080", SystemProxyText.BuildServerString(18080));
}