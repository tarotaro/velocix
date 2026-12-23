using System.IO.Pipes;
using System.Security.Principal;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Ipc;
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

    /// <summary>
    /// VELO-87: a client that stays connected must neither block other clients nor use up the
    /// retry budget, which ends the service process. Like the test above, an elevated runner
    /// passes either way; the rule itself is checked below.
    /// </summary>
    [Fact]
    public async Task ProductionPipe_HeldConnection_IsNotAFault()
    {
        string pipeName = $"g2m-{Guid.NewGuid().ToString("N")[..12]}";
        using var logs = new CapturingLoggerFactory();
        await using var host = new MultiLANServiceHost(
            new MultiLANServiceOptions
            {
                PipeName = pipeName,
                NicRefreshInterval = TimeSpan.FromHours(1),
                AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
            },
            logs, new MutableAdapterSource());
        await host.StartAsync();

        using var first = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await first.ConnectAsync(10_000);
        using var second = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        await second.ConnectAsync(10_000);
        await Task.Delay(200); // far longer than the whole retry budget

        Assert.Empty(logs.WithMessageContaining("accept loop fault"));
        Assert.False(host.IpcFailed.IsCompleted);
        Assert.Equal(IpcServiceState.Running, host.State);
        await host.StopAsync();
    }

    [Fact]
    public void ProductionAcl_OnlyTheServiceAccountMayAddInstances_NotInteractiveUsers()
    {
        if (!OperatingSystem.IsWindows()) return; // ACLs exist only on Windows

        var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var rights = new Dictionary<string, PipeAccessRights>();
        foreach (PipeAccessRule rule in IpcServer.CreatePipeSecurity(localService)
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            rights.Add(rule.IdentityReference.Value, rule.PipeAccessRights);
        }

        Assert.True(rights[localService.Value].HasFlag(PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance));
        Assert.False(rights[localService.Value].HasFlag(PipeAccessRights.ChangePermissions));
        Assert.False(rights[interactive.Value].HasFlag(PipeAccessRights.CreateNewInstance));
        Assert.Equal(4, rights.Count); // SYSTEM, Administrators, INTERACTIVE, the service account
    }
}
