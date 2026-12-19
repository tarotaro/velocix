using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Proxy;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Windows-only: the production pipe ACL (no injected pipe factory) must let the real GUI
/// client connect. Regression for VELO-31: INTERACTIVE was granted only ReadData|WriteData,
/// but <c>NamedPipeClientStream(InOut)</c> opens with GENERIC_READ|GENERIC_WRITE (which
/// includes SYNCHRONIZE and attribute rights), so every non-elevated GUI user was denied.
/// Meaningful when the test runs as a non-elevated interactive user (UAC-filtered admin or
/// standard user); an elevated runner passes via the Administrators rule either way.
/// </summary>
public class PipeAclTests
{
    [Fact]
    public async Task ProductionAcl_AllowsGuiClient_ReadAndProxyWrite()
    {
        if (!OperatingSystem.IsWindows()) return; // ACLs exist only on Windows

        string pipeName = $"MultiLAN.Ipc.AclTests.{Guid.NewGuid():N}";
        await using var host = new MultiLANServiceHost(
            new MultiLANServiceOptions
            {
                PipeName = pipeName,
                NicRefreshInterval = TimeSpan.FromHours(1),
            },
            adapterSource: new MutableAdapterSource());
        await host.StartAsync();

        var options = new IpcServiceConnectionOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10),
        };
        await using var client = new IpcServiceConnection(options, new NamedPipeIpcTransport(options));
        await client.ConnectAsync();

        Assert.True(client.Current.Availability == ServiceAvailability.Connected, client.Current.Detail);
        Assert.True(client.Current.ProxyControlSupported);

        ProxyCommandResult stop = await client.StopProxyAsync();
        Assert.True(stop.Success, stop.Error);
        Assert.Equal(IpcProxyState.Disabled, stop.Status!.State);

        await host.StopAsync();
    }
}
