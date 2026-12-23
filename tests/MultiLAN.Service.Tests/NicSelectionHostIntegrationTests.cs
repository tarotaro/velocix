using System.IO.Pipes;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Nics;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-56 end-to-end over the real named pipe: the GUI client's <c>nics.select</c> write and
/// the <c>nics</c> read reach the host, the selection survives inventory changes (disconnect /
/// recovery / re-add), non-candidate names are rejected, and the engine keeps serving after
/// every step. Uses the same pipe-factory injection as the Phase 4 host tests.
/// </summary>
public class NicSelectionHostIntegrationTests
{
    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static Func<NamedPipeServerStream> TestPipeFactory(string pipeName)
        => () => new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8);

    private static MultiLANServiceOptions TestOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        NicRefreshInterval = TimeSpan.FromHours(1), // deterministic: tests drive RefreshNow()
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
    };

    private static IpcServiceConnection CreateClient(string pipeName)
    {
        var options = new IpcServiceConnectionOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(5),
        };
        return new IpcServiceConnection(options, new NamedPipeIpcTransport(options));
    }

    [Fact]
    public async Task SelectOverIpc_RoundTrips_AndSurvivesDisconnectAndRecovery()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

        await using var client = CreateClient(pipeName);
        await client.ConnectAsync();

        // Default state: automatic, reported with the inventory.
        Assert.NotNull(client.Current.NicSelection);
        Assert.Equal(IpcNicSelectionMode.Auto, client.Current.NicSelection!.Mode);

        // Explicit selection of ONE candidate over the real pipe (consent included by the client).
        NicSelectionCommandResult result = await client.SelectNicsAsync(new[] { "ether-a" });
        Assert.True(result.Success, result.Error);
        Assert.Equal(IpcNicSelectionMode.Explicit, result.Selection!.Mode);
        Assert.Equal(new[] { "ether-a" }, result.Selection.ActiveNames);
        Assert.Empty(result.Selection.UnavailableNames);

        // The next snapshot (pushed by the client's post-command refresh) carries it.
        await client.RefreshAsync();
        Assert.Equal(IpcNicSelectionMode.Explicit, client.Current.NicSelection!.Mode);
        Assert.Equal(new[] { "ether-a" }, client.Current.NicSelection!.Names);

        // Disconnect: ether-a leaves the machine — it stays selected but is not usable.
        source.Remove("ether-a");
        host.RefreshNow();
        IpcNicSelection afterDisconnect = host.GetSelection();
        Assert.Empty(afterDisconnect.ActiveNames);
        Assert.Equal(new[] { "ether-a" }, afterDisconnect.UnavailableNames);
        Assert.NotEmpty(afterDisconnect.Detail);

        // The service still serves reads and the engine session is alive (statistics work).
        await client.RefreshAsync();
        Assert.NotNull(client.Current.Statistics);

        // Recovery: the NIC comes back — the selection re-applies itself with no further command.
        source.AddEthernet("ether-a", "Intel 2.5G Ethernet", "127.0.0.1", 0);
        host.RefreshNow();
        IpcNicSelection afterRecovery = host.GetSelection();
        Assert.Equal(new[] { "ether-a" }, afterRecovery.ActiveNames);
        Assert.Empty(afterRecovery.UnavailableNames);

        // Back to automatic.
        result = await client.SelectNicsAsync(Array.Empty<string>());
        Assert.True(result.Success, result.Error);
        Assert.Equal(IpcNicSelectionMode.Auto, result.Selection!.Mode);
        Assert.Empty(result.Selection.Names);

        await host.StopAsync();
    }

    [Fact]
    public async Task Select_NonCandidate_IsRejected_AndChangesNothing()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

        // Virtual adapters can never be selected: the host rejects the whole request and keeps
        // the previous (automatic) selection untouched.
        await Assert.ThrowsAsync<NicSelectionRejectedException>(() =>
            host.SelectAsync(new IpcNicSelectParams { NicNames = new[] { "Tailscale" }, UserConsent = true }));
        Assert.Equal(IpcNicSelectionMode.Auto, host.GetSelection().Mode);

        // Unknown names are rejected too.
        await Assert.ThrowsAsync<NicSelectionRejectedException>(() =>
            host.SelectAsync(new IpcNicSelectParams { NicNames = new[] { "ether-a", "nope" }, UserConsent = true }));
        Assert.Equal(IpcNicSelectionMode.Auto, host.GetSelection().Mode);

        // Candidate names match case-insensitively and are stored in the inventory's spelling.
        IpcNicSelection selected = await host.SelectAsync(
            new IpcNicSelectParams { NicNames = new[] { "ETHER-A" }, UserConsent = true });
        Assert.Equal(new[] { "ether-a" }, selected.Names);

        await host.StopAsync();
    }

    [Fact]
    public async Task NicList_CarriesSelectionAndWirelessFlag()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

       IpcNicListResult nics = host.BuildNicList();
        Assert.NotNull(nics.Selection);
        Assert.Equal(IpcNicSelectionMode.Auto, nics.Selection!.Mode);
        // The synthetic inventory is Ethernet candidates + a tunnel: no wireless adapters, so
        // the new display flag is false everywhere (it only mirrors the descriptor's type).
        Assert.All(nics.Nics, n => Assert.False(n.IsWireless));

        await host.StopAsync();
    }

    [Fact]
    public async Task ExplicitWirelessSelection_UsesItForNewConnections_AndRejoinsAfterRecovery()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        source.AddWireless("Wi-Fi", "Intel Wi-Fi 6E", "127.0.0.1", 0);
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName), adapterSource: source, pipeFactory: TestPipeFactory(pipeName));
        await host.StartAsync();

        IpcNicInfo wifi = Assert.Single(host.BuildNicList().Nics, n => n.Name == "Wi-Fi");
        Assert.False(wifi.IsCandidate);
        Assert.True(wifi.IsExplicitlySelectable);
        Assert.Equal(IpcNicSelectionMode.Auto, host.GetSelection().Mode);

        IpcNicSelection selected = await host.SelectAsync(new IpcNicSelectParams
        {
            NicNames = new[] { "ether-a", "Wi-Fi" },
            UserConsent = true,
        });
        Assert.Equal(new[] { "ether-a", "Wi-Fi" }, selected.Names);
        Assert.Equal(new[] { "ether-a", "Wi-Fi" }, selected.ActiveNames);

        source.SetOperationalStatus("Wi-Fi", System.Net.NetworkInformation.OperationalStatus.Down);
        host.RefreshNow();
        IpcNicSelection disconnected = host.GetSelection();
        Assert.Equal(new[] { "ether-a" }, disconnected.ActiveNames);
        Assert.Equal(new[] { "Wi-Fi" }, disconnected.UnavailableNames);

        source.SetOperationalStatus("Wi-Fi", System.Net.NetworkInformation.OperationalStatus.Up);
        host.RefreshNow();
        Assert.Equal(new[] { "ether-a", "Wi-Fi" }, host.GetSelection().ActiveNames);

        await host.StopAsync();
    }
}
