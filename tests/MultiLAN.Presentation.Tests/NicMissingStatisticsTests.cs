using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// NIC rows without statistics (VELO-268), driven through the real IPC client over a mock
/// transport: "service not connected" and "connected, but nothing reported for this NIC" are
/// distinct, and neither is confused with a measured 0 or an unmeasured TCP RTT.
/// </summary>
public sealed class NicMissingStatisticsTests
{
    private const string Measured = "Ethernet (Killer E3100G 2.5G)";
    private const string Candidate = "Ethernet 2 (USB 2.5GbE)";
    private const string Excluded = "Tailscale";

    private const string NotConnectedJa = "—（サービス未接続）";
    private const string NotConnectedEn = "— (service not connected)";
    private const string NotReportedJa = "—（統計未取得）";
    private const string NotReportedEn = "— (no statistics)";

    [Fact]
    public async Task Connected_MissingStatistics_AreNotLabelledAsDisconnected()
    {
        var loc = new LocalizationManager();
        await using var connection = new IpcServiceConnection(transport: new FakeService());
        using var vm = new DashboardViewModel(new MockNicInventory(), connection, loc);
        AssertCells(vm, Measured, NotConnectedJa);
        AssertCells(vm, Excluded, NotConnectedJa);

        await connection.ConnectAsync();

        Assert.False(Row(vm, Excluded).IsCandidate);
        Assert.True(Row(vm, Candidate).IsCandidate);
        AssertCells(vm, Excluded, NotReportedJa);
        AssertCells(vm, Candidate, NotReportedJa);

        loc.Language = AppLanguage.English;
        AssertCells(vm, Excluded, NotReportedEn);
        AssertCells(vm, Candidate, NotReportedEn);
    }

    [Fact]
    public async Task Connected_MeasuredZero_AndUnmeasuredRtt_KeepTheirOwnText()
    {
        var loc = new LocalizationManager();
        await using var connection = new IpcServiceConnection(transport: new FakeService());
        using var vm = new DashboardViewModel(new MockNicInventory(), connection, loc);
        await connection.ConnectAsync();

        NicRowViewModel row = Row(vm, Measured);
        Assert.Equal("0 B", row.SentText);
        Assert.Equal("0 B", row.ReceivedText);
        Assert.Equal("未実測", row.TcpRttText);
        loc.Language = AppLanguage.English;
        Assert.Equal("Not measured", row.TcpRttText);
    }

    [Theory]
    [InlineData(false)] // unreachable -> Unavailable
    [InlineData(true)]  // access denied -> Error
    public async Task Disconnect_AndReconnect_UpdateEveryCell(bool accessDenied)
    {
        var loc = new LocalizationManager { Language = AppLanguage.English };
        var service = new FakeService();
        await using var connection = new IpcServiceConnection(transport: service);
        using var vm = new DashboardViewModel(new MockNicInventory(), connection, loc);
        await connection.ConnectAsync();

        service.Failure = accessDenied ? new UnauthorizedAccessException() : new IOException("Pipe is broken.");
        List<string?> changed = Record(Row(vm, Excluded));
        await connection.RefreshAsync();
        AssertCellsRaised(changed);
        foreach (string name in new[] { Measured, Candidate, Excluded })
            AssertCells(vm, name, NotConnectedEn);

        loc.Language = AppLanguage.Japanese;
        AssertCells(vm, Excluded, NotConnectedJa);

        service.Failure = null;
        changed.Clear();
        await connection.RefreshAsync();
        AssertCellsRaised(changed);
        AssertCells(vm, Excluded, NotReportedJa);
        AssertCells(vm, Candidate, NotReportedJa);
        Assert.Equal("0 B", Row(vm, Measured).SentText);
    }

    [Fact]
    public async Task StatisticsArrivingLater_ReplaceTheMissingLabel_AndLanguageSwitchRaisesEveryCell()
    {
        var loc = new LocalizationManager();
        var service = new FakeService();
        await using var connection = new IpcServiceConnection(transport: service);
        using var vm = new DashboardViewModel(new MockNicInventory(), connection, loc);
        await connection.ConnectAsync();

        NicRowViewModel row = Row(vm, Candidate);
        List<string?> changed = Record(row);
        loc.Language = AppLanguage.English;
        AssertCellsRaised(changed);

        service.Reported = new[] { Measured, Candidate };
        changed.Clear();
        await connection.RefreshAsync();
        AssertCellsRaised(changed);
        Assert.Equal("0 B", row.SentText);
        Assert.Equal("0 B", row.ReceivedText);
        Assert.Equal("Not measured", row.TcpRttText);
        AssertCells(vm, Excluded, NotReportedEn);
    }

    [Fact]
    public async Task ManualRefresh_WhileConnected_KeepsTheMissingLabelOnTheNewRows()
    {
        await using var connection = new IpcServiceConnection(transport: new FakeService());
        using var vm = new DashboardViewModel(new MockNicInventory(), connection, new LocalizationManager());
        await connection.ConnectAsync();

        vm.Refresh();

        AssertCells(vm, Excluded, NotReportedJa);
    }

    private static NicRowViewModel Row(DashboardViewModel vm, string name) => vm.Nics.Single(n => n.Name == name);

    private static void AssertCells(DashboardViewModel vm, string name, string expected)
    {
        NicRowViewModel row = Row(vm, name);
        Assert.Equal(new[] { expected, expected, expected }, new[] { row.SentText, row.ReceivedText, row.TcpRttText });
    }

    private static List<string?> Record(NicRowViewModel row)
    {
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        return changed;
    }

    private static void AssertCellsRaised(List<string?> changed)
    {
        Assert.Contains(nameof(NicRowViewModel.SentText), changed);
        Assert.Contains(nameof(NicRowViewModel.ReceivedText), changed);
        Assert.Contains(nameof(NicRowViewModel.TcpRttText), changed);
    }

    /// <summary>Mock service: zero-byte statistics without RTT for the <see cref="Reported"/> NICs only.</summary>
    private sealed class FakeService : IIpcTransport
    {
        public Exception? Failure { get; set; }
        public string[] Reported { get; set; } = { Measured };

        public Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) return Task.FromException<IpcResponse>(Failure);
            return Task.FromResult(request.Method switch
            {
                IpcMethods.Status => IpcResponse.Success(request.Id, new IpcStatusResult
                {
                    State = IpcServiceState.Running, Version = "0.1.0", UptimeSeconds = 1, CandidateNicCount = 2, AccelerationActive = false,
                }),
                IpcMethods.Nics => IpcResponse.Success(request.Id, new IpcNicListResult
                {
                    Nics = new[]
                    {
                        new IpcNicInfo { Name = Measured, Description = "Mock NIC", IsCandidate = true },
                        new IpcNicInfo { Name = Candidate, Description = "Mock NIC", IsCandidate = true },
                        new IpcNicInfo { Name = Excluded, Description = "Mock VPN", IsCandidate = false, IsVirtual = true, ExclusionReason = "virtual/VPN adapter" },
                    },
                }),
                IpcMethods.Statistics => IpcResponse.Success(request.Id, new EngineStatistics
                {
                    GeneratedAtUtc = DateTimeOffset.UtcNow,
                    Strategy = "LeastConnections",
                    PerNic = Reported.Select(name => new NicStatistics
                    {
                        NicName = name, LocalAddress = "192.168.1.20", InterfaceIndex = 12,
                    }).ToArray(),
                    Failures = Array.Empty<ConnectionFailureInfo>(),
                }),
                _ => IpcResponse.Failure(request.Id, IpcErrorCode.UnknownMethod, "Unknown method."),
            });
        }
    }
}
