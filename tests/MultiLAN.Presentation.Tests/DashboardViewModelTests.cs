using System.Collections.Generic;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

public sealed class DashboardViewModelTests
{
    private static DashboardViewModel Build(
        IServiceConnection service,
        INicInventory? inventory = null,
        LocalizationManager? loc = null)
        => new(inventory ?? new MockNicInventory(), service, loc ?? new LocalizationManager());

    [Fact]
    public void ServiceUnavailable_ShowsExplicitUnavailableState_NoLiveStats()
    {
        using var vm = Build(new UnavailableServiceConnection());

        Assert.Equal(ServiceAvailability.Unavailable, vm.ServiceAvailability);
        Assert.False(vm.IsServiceConnected);
        Assert.False(vm.IsAccelerationActive);
        Assert.Equal("利用不可", vm.ServiceStatusText);
        Assert.Equal("不明", vm.AccelerationStateText);
        // Live figures must read as unavailable, never as a measured success.
        Assert.Contains("サービス未接続", vm.TotalSentText);
        Assert.Contains("サービス未接続", vm.TotalReceivedText);
        Assert.Equal("—", vm.StrategyText);
        Assert.Equal(0, vm.ConnectionCount);
        Assert.False(string.IsNullOrEmpty(vm.ServiceDetail));
    }

    [Fact]
    public void CandidateNicCount_CountsOnlyCandidates()
    {
        using var vm = Build(new UnavailableServiceConnection());

        // MockNicInventory has two physical candidates + one excluded Tailscale.
        Assert.Equal(2, vm.CandidateNicCount);
        Assert.Equal(3, vm.Nics.Count);
    }

    [Fact]
    public void NicRow_ReportedLinkSpeed_DistinctFromMeasured()
    {
        using var vm = Build(new UnavailableServiceConnection());

        NicRowViewModel row = Assert.Single(vm.Nics, n => n.Name == "Ethernet (Killer E3100G 2.5G)");

        Assert.Equal("2.5 Gbps", row.ReportedLinkSpeedText);
        // Measured throughput is a separate field and is never presented as the link speed.
        Assert.Equal("未実測", row.MeasuredThroughputText);
        Assert.NotEqual(row.ReportedLinkSpeedText, row.MeasuredThroughputText);
    }

    [Fact]
    public void MockConnectedService_PopulatesLiveStats()
    {
        using var vm = Build(new MockServiceConnection());

        Assert.Equal(ServiceAvailability.Connected, vm.ServiceAvailability);
        Assert.True(vm.IsServiceConnected);
        Assert.True(vm.IsAccelerationActive);
        Assert.Equal("LeastConnections", vm.StrategyText);
        Assert.Equal(8, vm.ConnectionCount);
        Assert.Equal("有効", vm.AccelerationStateText);

        NicRowViewModel row = Assert.Single(vm.Nics, n => n.Name == "Ethernet (Killer E3100G 2.5G)");
        Assert.True(row.HasLiveStatistics);
        Assert.Equal(4, row.ConnectionsEstablished);
        Assert.Equal("700.00 MB", row.SentText); // 734_003_200 bytes
    }

    [Fact]
    public void SnapshotChanged_UpdatesLiveFigures()
    {
        var service = new MockServiceConnection(ServiceSnapshot.Unavailable());
        using var vm = Build(service);

        Assert.Equal(0, vm.ConnectionCount);
        Assert.False(vm.IsServiceConnected);

        service.Push(MockServiceConnection.SampleConnected());

        Assert.True(vm.IsServiceConnected);
        Assert.Equal(8, vm.ConnectionCount);
        NicRowViewModel row = Assert.Single(vm.Nics, n => n.Name == "Ethernet 2 (USB 2.5GbE)");
        Assert.True(row.HasLiveStatistics);
    }

    [Fact]
    public void LanguageSwitch_UpdatesLocalizedText()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        using var vm = Build(new UnavailableServiceConnection(), loc: loc);

        Assert.Equal("利用不可", vm.ServiceStatusText);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        loc.Language = AppLanguage.English;

        Assert.Equal("Unavailable", vm.ServiceStatusText);
        Assert.Contains(nameof(DashboardViewModel.ServiceStatusText), changed);
    }

    [Fact]
    public void Dispatch_IsUsedForSnapshotUpdates()
    {
        var service = new MockServiceConnection(ServiceSnapshot.Unavailable());
        int dispatchCalls = 0;
        var vm = new DashboardViewModel(
            new MockNicInventory(), service, new LocalizationManager(),
            action => { dispatchCalls++; action(); });

        service.Push(MockServiceConnection.SampleConnected());

        Assert.Equal(1, dispatchCalls);
        vm.Dispose();
    }

    [Fact]
    public void Refresh_RebuildsNicRows()
    {
        using var vm = Build(new UnavailableServiceConnection());
        int before = vm.Nics.Count;

        vm.Refresh();

        Assert.Equal(before, vm.Nics.Count);
        Assert.True(vm.HasNics);
    }

    [Fact]
    public void Refresh_DetachesOldRowsFromLocalizer()
    {
        var loc = new LocalizationManager(AppLanguage.Japanese);
        using var vm = Build(new UnavailableServiceConnection(), loc: loc);

        // Capture a row from the first build, then rebuild the collection.
        NicRowViewModel staleRow = vm.Nics[0];
        int staleEvents = 0;
        staleRow.PropertyChanged += (_, _) => staleEvents++;

        vm.Refresh();           // discards staleRow and builds fresh rows
        loc.Language = AppLanguage.English;

        // The discarded row must no longer react to the shared localizer.
        Assert.Equal(0, staleEvents);
    }
}
