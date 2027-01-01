using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-86: what the dashboard displays for each G2-b/c failure, with the IPC transport
/// scripted. View-model text only; WPF rendering stays a real-machine check. Case ids map to
/// docs/ACCEPTANCE_RUNBOOK.md §2.6.
/// </summary>
[Trait("Gate", "G2-mock")]
public sealed class G2MockGuiStateTests
{
    public enum Fault { None, NotRunning, BrokenPipe, Denied, VersionMismatch, Malformed }

    [Theory]
    [Trait("Case", "G2M-11")]
    [InlineData(Fault.NotRunning, "利用不可", "Unavailable", "is the service running?")]
    [InlineData(Fault.BrokenPipe, "利用不可", "Unavailable", "Service unreachable")]
    [InlineData(Fault.Denied, "エラー", "Error", "Access denied")]
    [InlineData(Fault.VersionMismatch, "エラー", "Error", "ProtocolMismatch")]
    [InlineData(Fault.Malformed, "エラー", "Error", "Malformed")]
    public async Task ConnectedThenFault_ShowsStateAndReason_WithoutStaleData_ThenRecovers(
        Fault fault, string japanese, string english, string reason)
    {
        var transport = new ScriptedTransport { ProxyRunning = true };
        await using var connection = new IpcServiceConnection(transport: transport);
        var localizer = new LocalizationManager(AppLanguage.Japanese);
        using var dashboard = new DashboardViewModel(new MockNicInventory(), connection, localizer, confirm: (_, _) => true);
        await connection.ConnectAsync();
        Assert.Equal("待受中", dashboard.ProxyStateText);

        transport.Fault = fault;
        await connection.RefreshAsync();

        Assert.Equal(japanese, dashboard.ServiceStatusText);
        string diagnostic = dashboard.ServiceDetail;
        Assert.Contains(reason, diagnostic);
        Assert.Equal("不明", dashboard.ProxyStateText);
        Assert.Equal("—", dashboard.ProxyEndpointText);
        Assert.False(dashboard.IsAccelerationActive);
        Assert.False(dashboard.IsServiceConnected);
        Assert.False(dashboard.ToggleProxyCommand.CanExecute(null));
        Assert.Equal(localizer.Get("Stats.Unavailable"), dashboard.TotalSentText);
        localizer.Language = AppLanguage.English;
        Assert.Equal(english, dashboard.ServiceStatusText);
        Assert.Equal(diagnostic, dashboard.ServiceDetail);

        transport.Fault = Fault.None;
        await connection.RefreshAsync();
        Assert.Equal("Connected", dashboard.ServiceStatusText);
        Assert.Equal("Listening", dashboard.ProxyStateText);
        Assert.True(dashboard.ToggleProxyCommand.CanExecute(null));
    }

    [Theory]
    [Trait("Case", "G2M-12")]
    [InlineData(false, Fault.NotRunning, "Service unreachable")]
    [InlineData(true, Fault.NotRunning, "Service unreachable")]
    [InlineData(false, Fault.Denied, "Access denied")]
    [InlineData(true, Fault.Denied, "Access denied")]
    public async Task ServiceLostBeforeTheClick_ToggleReportsWhy_AndNeverClaimsSuccess(
        bool proxyRunning, Fault fault, string reason)
    {
        var transport = new ScriptedTransport { ProxyRunning = proxyRunning };
        await using var connection = new IpcServiceConnection(transport: transport);
        using var dashboard = new DashboardViewModel(
            new MockNicInventory(), connection, new LocalizationManager(), confirm: (_, _) => true);
        await connection.ConnectAsync();

        transport.Fault = fault; // the dashboard still shows the last good snapshot
        await dashboard.ToggleProxyAsync();

        Assert.StartsWith("プロキシ操作に失敗しました:", dashboard.ProxyMessage);
        Assert.Contains(reason, dashboard.ProxyMessage);
        Assert.Equal("不明", dashboard.ProxyStateText);
        Assert.False(dashboard.IsProxyBusy);
        Assert.False(dashboard.CanToggleProxy);
    }

    [Fact]
    [Trait("Case", "G2M-13")]
    public async Task GuiDiesWhileAccelerating_NextGuiRestoresFromDisk_EvenWithoutTheService()
    {
        string directory = Directory.CreateTempSubdirectory("g2m-").FullName;
        try
        {
            string backupPath = Path.Combine(directory, "backup.json");
            var windows = new InMemorySystemProxyStore(); // the Windows setting outlives the GUI process
            WinInetProxySettings original = windows.Current;

            using (BrowserAccelerationViewModel first = Browser(windows, backupPath, proxyRunning: true))
            {
                await first.EnableAsync();
                Assert.True(first.IsManaged, first.Message);
            }
            Assert.Equal("127.0.0.1:18080", windows.Current.ProxyServer); // no exit hook ran

            using BrowserAccelerationViewModel next = Browser(windows, backupPath, proxyRunning: false);
            Assert.True(next.IsManaged);
            Assert.NotEqual(string.Empty, next.GateWarningText);

            await next.DisableAsync();

            Assert.Equal("元のプロキシ設定に復元しました。", next.Message);
            Assert.Equal(original, windows.Current);
            Assert.False(next.IsManaged);
            Assert.Null(new JsonFileSystemProxyBackupStore(backupPath).Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static BrowserAccelerationViewModel Browser(ISystemProxyStore windows, string backupPath, bool proxyRunning) => new(
        new SystemProxyManagerControl(new SystemProxyManager(windows, new JsonFileSystemProxyBackupStore(backupPath))),
        new LocalizationManager(AppLanguage.Japanese),
        () => "127.0.0.1:18080",
        confirm: (_, _) => true,
        isLocalProxyRunning: () => proxyRunning);

    private sealed class ScriptedTransport : IIpcTransport
    {
        public Fault Fault { get; set; }
        public bool ProxyRunning { get; init; }

        public Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default) => Fault switch
        {
            Fault.NotRunning => throw new TimeoutException("Timed out connecting to service pipe (is the service running?)."),
            Fault.BrokenPipe => throw new IOException("Pipe is broken."),
            Fault.Denied => throw new UnauthorizedAccessException("Access to the path is denied."),
            Fault.VersionMismatch => Task.FromResult(new IpcResponse { Id = request.Id, Ok = true, Protocol = IpcProtocol.Version + 1 }),
            Fault.Malformed => Task.FromResult(IpcResponse.Success(request.Id, "not an object")),
            _ => Task.FromResult(IpcResponse.Success(request.Id, Result(request.Method))),
        };

        private object Result(string? method) => method switch
        {
            IpcMethods.Status => new IpcStatusResult { State = IpcServiceState.Running, Version = "0.1.0", UptimeSeconds = 1, CandidateNicCount = 2, AccelerationActive = ProxyRunning },
            IpcMethods.Nics => new IpcNicListResult { Nics = Array.Empty<IpcNicInfo>() },
            IpcMethods.Statistics => MockServiceConnection.SampleStatistics(),
            IpcMethods.ProxyStatus => new IpcProxyStatusResult
            {
                State = ProxyRunning ? IpcProxyState.Running : IpcProxyState.Disabled,
                Enabled = ProxyRunning,
                Port = 18080,
                ListenEndPoint = ProxyRunning ? "127.0.0.1:18080" : null,
            },
            IpcMethods.EngineStrategy => MockServiceConnection.SampleStrategy(saved: null),
            _ => throw new InvalidOperationException($"unexpected method {method}"),
        };
    }
}
