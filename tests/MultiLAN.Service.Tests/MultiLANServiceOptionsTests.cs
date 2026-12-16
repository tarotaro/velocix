using MultiLAN.Core.Ipc;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>Validation guards for the host/IPC configuration.</summary>
public class MultiLANServiceOptionsTests
{
    [Fact]
    public void Defaults_AreValid()
    {
        var options = new MultiLANServiceOptions();
        Assert.Same(options, options.Validate());
        Assert.Equal(IpcProtocol.DefaultPipeName, options.PipeName);
        Assert.Equal(IpcProtocol.DefaultMaxRequestBytes, options.MaxRequestBytes);
        Assert.Equal(IpcProtocol.DefaultMaxResponseBytes, options.MaxResponseBytes);
    }

    [Fact]
    public void InvalidValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { PipeName = " " }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { MaxRequestBytes = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { MaxResponseBytes = -1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { MaxConcurrentConnections = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { ConnectionIdleTimeout = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { NicRefreshInterval = TimeSpan.FromSeconds(-1) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { AcceptLoopRetryDelay = TimeSpan.FromSeconds(-1) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MultiLANServiceOptions { MaxAcceptLoopRetries = -1 }.Validate());
    }
}