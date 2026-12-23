using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-86: the G2-b/c flows that need no real machine, driven through the same objects the
/// desktop app wires together: dashboard view model → IPC client → named pipe → service host.
/// Case ids (G2M-xx) map to docs/ACCEPTANCE_RUNBOOK.md §2.6; run them alone with
/// <c>dotnet test --filter "Gate=G2-mock"</c>.
///
/// These are NOT G2 evidence. SCM registration/recovery, real pipe-ACL enforcement, the event
/// log and WPF rendering are outside this suite, and passing it never moves G2 off PARTIAL.
/// </summary>
[Trait("Gate", "G2-mock")]
public sealed class G2MockAcceptanceTests
{
    [Fact]
    [Trait("Case", "G2M-01")]
    public async Task GuiPolling_FollowsServiceStartStopAndRestart()
    {
        string pipe = G2Gui.UniquePipeName();
        await using var gui = new G2Gui(pipe);
        await using MultiLANServiceHost host = CreateHost(pipe);

        // GUI first, service not started yet.
        await gui.Connection.ConnectAsync();
        AssertShowsUnavailable(gui);

        gui.Connection.StartPolling(TimeSpan.FromMilliseconds(50));
        for (int lifetime = 1; lifetime <= 2; lifetime++)
        {
            await host.StartAsync();
            await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Connected, $"connect #{lifetime}");
            Assert.Equal("接続済み", gui.Dashboard.ServiceStatusText);
            Assert.True(gui.Dashboard.IsServiceConnected);
            Assert.Equal("停止中", gui.Dashboard.ProxyStateText);

            await host.StopAsync();
            await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, $"disconnect #{lifetime}");
            AssertShowsUnavailable(gui);
        }
    }

    [Fact]
    [Trait("Case", "G2M-02")]
    public async Task ProxyToggle_WithConsent_OpensThenReleasesThePort()
    {
        string pipe = G2Gui.UniquePipeName();
        await using MultiLANServiceHost host = CreateHost(pipe);
        await host.StartAsync();
        await using var gui = new G2Gui(pipe);
        await gui.ConnectAsync();

        await gui.Dashboard.ToggleProxyAsync();

        Assert.Equal(string.Empty, gui.Dashboard.ProxyMessage);
        Assert.Equal(1, gui.ConfirmationsShown);
        Assert.Equal("待受中", gui.Dashboard.ProxyStateText);
        Assert.Equal($"127.0.0.1:{gui.Port}", gui.Dashboard.ProxyEndpointText);
        Assert.Equal("有効", gui.Dashboard.AccelerationStateText);
        Assert.True(await G2Gui.IsListeningAsync(gui.Port));

        await gui.Dashboard.ToggleProxyAsync();

        Assert.Equal(string.Empty, gui.Dashboard.ProxyMessage);
        Assert.Equal(1, gui.ConfirmationsShown); // stopping never asks
        Assert.Equal("停止中", gui.Dashboard.ProxyStateText);
        Assert.Equal("—", gui.Dashboard.ProxyEndpointText);
        Assert.Equal("無効", gui.Dashboard.AccelerationStateText);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
    }

    [Fact]
    [Trait("Case", "G2M-03")]
    public async Task ConsentDeclinedInGui_NeverReachesTheService()
    {
        string pipe = G2Gui.UniquePipeName();
        using var logs = new CapturingLoggerFactory();
        await using MultiLANServiceHost host = CreateHost(pipe, logs);
        await host.StartAsync();
        await using var gui = new G2Gui(pipe) { UserAgrees = false };
        await gui.ConnectAsync();

        await gui.Dashboard.ToggleProxyAsync();

        Assert.Equal(1, gui.ConfirmationsShown);
        Assert.Equal("プロキシの有効化をキャンセルしました。", gui.Dashboard.ProxyMessage);
        Assert.Equal("停止中", gui.Dashboard.ProxyStateText);
        Assert.Equal(IpcProxyState.Disabled, host.Proxy.GetStatus().State);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
        Assert.Empty(logs.WithMessageContaining("proxy.start"));
    }

    [Fact]
    [Trait("Case", "G2M-04")]
    public async Task ConsentMissingOnTheWire_IsRejectedByTheService_AndAudited()
    {
        string pipe = G2Gui.UniquePipeName();
        using var logs = new CapturingLoggerFactory();
        await using MultiLANServiceHost host = CreateHost(pipe, logs);
        await host.StartAsync();
        int port = G2Gui.FreePort();

        // A client that skips the GUI dialog altogether.
        IpcResponse response = await new NamedPipeIpcTransport(G2Gui.ClientOptions(pipe)).RequestAsync(new IpcRequest
        {
            Id = 7,
            Method = IpcMethods.ProxyStart,
            Protocol = IpcProtocol.Version,
            Params = System.Text.Json.JsonSerializer.SerializeToElement(
                new IpcProxyStartParams { Port = port, UserConsent = false }, IpcJson.Options),
        });

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCode.ConsentRequired, response.Error!.Code);
        Assert.Equal(IpcProxyState.Disabled, host.Proxy.GetStatus().State);
        Assert.False(await G2Gui.IsListeningAsync(port));
        CapturedLogEntry audit = Assert.Single(logs.WithMessageContaining("rejected: no user consent"));
        Assert.Equal(LogLevel.Warning, audit.Level);
    }

    /// <summary>
    /// The denial is injected at the client transport: this covers what the GUI does with a
    /// denied pipe, not whether Windows denies it (that is the real-machine G2-c check).
    /// </summary>
    [Fact]
    [Trait("Case", "G2M-05")]
    public async Task ConnectionDenied_ShowsPermissionError_LeavesServiceAlone_ThenRecovers()
    {
        string pipe = G2Gui.UniquePipeName();
        await using MultiLANServiceHost host = CreateHost(pipe);
        await host.StartAsync();
        await using var gui = new G2Gui(pipe);
        await gui.ConnectAsync();
        await gui.Dashboard.ToggleProxyAsync();
        Assert.Equal("待受中", gui.Dashboard.ProxyStateText);

        gui.Transport.Deny = true;
        await gui.Connection.RefreshAsync();

        Assert.Equal("エラー", gui.Dashboard.ServiceStatusText);
        Assert.Contains("Access denied", gui.Dashboard.ServiceDetail);
        Assert.False(gui.Dashboard.IsServiceConnected);
        Assert.False(gui.Dashboard.CanToggleProxy);
        Assert.Equal("不明", gui.Dashboard.ProxyStateText);
        Assert.Equal("—（サービス未接続）", gui.Dashboard.TotalSentText);
        Assert.Equal(IpcServiceState.Running, host.State);
        Assert.Equal(IpcProxyState.Running, host.Proxy.GetStatus().State);

        gui.Transport.Deny = false;
        await gui.ConnectAsync();
        Assert.Equal("接続済み", gui.Dashboard.ServiceStatusText);
        Assert.Equal("待受中", gui.Dashboard.ProxyStateText);
    }

    /// <summary>
    /// The service cannot restore the per-user Windows proxy (only the GUI process owns it), so
    /// after a service stop the setting stays applied until the user stops browser acceleration.
    /// The Windows setting is an in-memory store here.
    /// </summary>
    [Fact]
    [Trait("Case", "G2M-06")]
    public async Task ServiceStopWhileAccelerating_WarnsThenRestoresOriginal_AndRestartStaysDisabled()
    {
        string pipe = G2Gui.UniquePipeName();
        await using MultiLANServiceHost host = CreateHost(pipe);
        await host.StartAsync();
        await using var gui = new G2Gui(pipe);
        WinInetProxySettings original = gui.WindowsProxy.Current;
        await gui.ConnectAsync();
        await gui.Dashboard.ToggleProxyAsync();
        await gui.Browser.EnableAsync();
        Assert.True(gui.Browser.IsManaged, gui.Browser.Message);
        Assert.Equal($"127.0.0.1:{gui.Port}", gui.WindowsProxy.Current.ProxyServer);
        Assert.Equal(string.Empty, gui.Browser.GateWarningText);

        await host.StopAsync();
        await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, "service stop", refresh: true);

        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
        Assert.True(gui.Browser.IsManaged);
        Assert.NotEqual(original, gui.WindowsProxy.Current);
        Assert.NotEqual(string.Empty, gui.Browser.GateWarningText);
        Assert.True(gui.Browser.CanDisable);

        await gui.Browser.DisableAsync();

        Assert.Equal("元のプロキシ設定に復元しました。", gui.Browser.Message);
        Assert.Equal(original, gui.WindowsProxy.Current);
        Assert.False(gui.Browser.IsManaged);

        await host.StartAsync();
        await gui.ConnectAsync();
        Assert.Equal("停止中", gui.Dashboard.ProxyStateText);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
        Assert.False(gui.Browser.CanEnable); // the gate stays closed until the user re-enables the proxy
    }

    [Fact]
    [Trait("Case", "G2M-07")]
    public async Task IpcServerGivesUp_HostReportsError_GuiShowsUnavailable_AndStopStillWorks()
    {
        string pipe = G2Gui.UniquePipeName();
        using var logs = new CapturingLoggerFactory();
        int created = 0;
        await using var host = new MultiLANServiceHost(
            Options(pipe, maxRetries: 1),
            logs,
            new MutableAdapterSource(),
            pipeFactory: () => Interlocked.Increment(ref created) == 1
                ? new NamedPipeServerStream(pipe, PipeDirection.InOut, 8)
                : throw new IOException("synthetic persistent pipe fault"));
        await host.StartAsync();

        // The first request consumes the only pipe that can ever be created.
        await new NamedPipeIpcTransport(G2Gui.ClientOptions(pipe)).RequestAsync(
            new IpcRequest { Id = 1, Method = IpcMethods.Status, Protocol = IpcProtocol.Version });
        await G2Gui.WaitUntilAsync(() => host.State == IpcServiceState.Error, () => $"host state {host.State}");

        await using var gui = new G2Gui(pipe);
        await gui.Connection.ConnectAsync();

        AssertShowsUnavailable(gui);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Critical && e.Message.Contains("gave up"));

        await host.StopAsync();
        Assert.Equal(IpcServiceState.Stopped, host.State);
    }

    private static MultiLANServiceOptions Options(string pipe, int maxRetries = 5) => new()
    {
        PipeName = pipe,
        NicRefreshInterval = TimeSpan.FromHours(1),
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
        MaxAcceptLoopRetries = maxRetries,
    };

    private static MultiLANServiceHost CreateHost(string pipe, ILoggerFactory? logs = null) => new(
        Options(pipe), logs, new MutableAdapterSource(),
        pipeFactory: () => new NamedPipeServerStream(pipe, PipeDirection.InOut, 8));

    private static void AssertShowsUnavailable(G2Gui gui)
    {
        Assert.Equal(ServiceAvailability.Unavailable, gui.Dashboard.ServiceAvailability);
        Assert.Equal("利用不可", gui.Dashboard.ServiceStatusText);
        Assert.StartsWith("Service unreachable:", gui.Dashboard.ServiceDetail);
        Assert.False(gui.Dashboard.IsServiceConnected);
        Assert.False(gui.Dashboard.IsAccelerationActive);
        Assert.False(gui.Dashboard.CanToggleProxy);
        Assert.Equal("不明", gui.Dashboard.ProxyStateText);
        Assert.Equal("—（サービス未接続）", gui.Dashboard.TotalSentText);
    }
}

/// <summary>
/// The desktop app's object graph (App.xaml.cs) without WPF: real view models and IPC client,
/// a scripted consent dialog, a mock NIC list and an in-memory Windows proxy store.
/// </summary>
internal sealed class G2Gui : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public G2Gui(string pipeName)
    {
        IpcServiceConnectionOptions options = ClientOptions(pipeName);
        Transport = new DeniableTransport(new NamedPipeIpcTransport(options));
        Connection = new IpcServiceConnection(options, Transport);

        var localizer = new LocalizationManager(AppLanguage.Japanese);
        Func<string, string, bool> confirm = (_, _) => { ConfirmationsShown++; return UserAgrees; };
        Browser = new BrowserAccelerationViewModel(
            new SystemProxyManagerControl(new SystemProxyManager(WindowsProxy, WindowsProxy)),
            localizer,
            () => $"127.0.0.1:{Port}",
            confirm,
            () => Connection.Current.Proxy is { State: IpcProxyState.Running });
        Dashboard = new DashboardViewModel(
            new MockNicInventory(), Connection, localizer,
            proxyControl: new FixedPortProxyControl(Connection, Port),
            confirm: confirm,
            browserAcceleration: Browser);
    }

    public int Port { get; } = FreePort();
    public bool UserAgrees { get; init; } = true;
    public int ConfirmationsShown { get; private set; }
    public InMemorySystemProxyStore WindowsProxy { get; } = new();
    public DeniableTransport Transport { get; }
    public IpcServiceConnection Connection { get; }
    public DashboardViewModel Dashboard { get; }
    public BrowserAccelerationViewModel Browser { get; }

    /// <summary>Short on purpose: macOS caps the backing socket path at 104 characters.</summary>
    public static string UniquePipeName() => $"g2m-{Guid.NewGuid().ToString("N")[..12]}";

    public static IpcServiceConnectionOptions ClientOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        ConnectTimeout = TimeSpan.FromSeconds(1),
        RequestTimeout = TimeSpan.FromSeconds(5),
    };

    public Task ConnectAsync()
        => WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Connected, "connect", refresh: true);

    /// <summary>Waits for a dashboard state; <paramref name="refresh"/> drives the refresh when polling is off.</summary>
    public async Task WaitForAsync(Func<DashboardViewModel, bool> condition, string what, bool refresh = false)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            if (refresh) await Connection.RefreshAsync();
            if (condition(Dashboard)) return;
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(25);
        }
        Assert.Fail($"Timed out waiting for '{what}': {Dashboard.ServiceStatusText} / {Dashboard.ServiceDetail}");
    }

    public static async Task WaitUntilAsync(Func<bool> condition, Func<string> describe)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) Assert.Fail($"Timed out: {describe()}");
            await Task.Delay(25);
        }
    }

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<bool> IsListeningAsync(int port)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        Dashboard.Dispose();
    }

    /// <summary>Passes requests to the real pipe unless denied, as a pipe ACL would surface it.</summary>
    internal sealed class DeniableTransport(IIpcTransport inner) : IIpcTransport
    {
        public volatile bool Deny;

        public Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
            => Deny
                ? Task.FromException<IpcResponse>(new UnauthorizedAccessException("Access to the path is denied."))
                : inner.RequestAsync(request, cancellationToken);
    }

    /// <summary>Swaps the default port 18080 for a free one, so a running VELOCIX is never touched.</summary>
    private sealed class FixedPortProxyControl(IProxyControlConnection inner, int port) : IProxyControlConnection
    {
        public Task<ProxyCommandResult> StartProxyAsync(int _, CancellationToken cancellationToken = default)
            => inner.StartProxyAsync(port, cancellationToken);

        public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
            => inner.StopProxyAsync(cancellationToken);
    }
}
