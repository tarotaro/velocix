using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>RTT on the dashboard (VELO-102): measured, not measured, and not connected are distinct.</summary>
public sealed class TcpRttDisplayTests
{
    private const string NicName = "Ethernet (Killer E3100G 2.5G)";

    private static NicStatistics Stats(TimeSpan? rtt, int samples) => new()
    {
        NicName = NicName, LocalAddress = "192.168.1.20", InterfaceIndex = 12,
        AverageConnectLatency = TimeSpan.FromMilliseconds(77), ConnectLatencySamples = 1,
        AverageTcpRtt = rtt, TcpRttSamples = samples,
    };

    [Fact]
    public void Connected_ShowsMeasuredRtt()
    {
        using var vm = new DashboardViewModel(new MockNicInventory(), new MockServiceConnection(), new LocalizationManager());
        Assert.Equal("1.60 ms (n=9)", vm.TcpRttText);
        Assert.Equal("1.20 ms (n=5)", vm.Nics.Single(n => n.Name == NicName).TcpRttText);
    }

    [Fact]
    public void NotConnected_ShowsUnavailable()
    {
        using var vm = new DashboardViewModel(new MockNicInventory(), new UnavailableServiceConnection(), new LocalizationManager());
        Assert.Contains("サービス未接続", vm.TcpRttText);
        Assert.All(vm.Nics, n => Assert.Contains("サービス未接続", n.TcpRttText));
    }

    [Fact]
    public void MissingRtt_ShowsNotMeasured_NeverTheConnectLatency()
    {
        var loc = new LocalizationManager();
        using var vm = new DashboardViewModel(new MockNicInventory(), new UnavailableServiceConnection(), loc);
        NicRowViewModel row = vm.Nics.Single(n => n.Name == NicName);

        row.UpdateStatistics(Stats(null, 0), isServiceConnected: true);
        Assert.Equal("未実測", row.TcpRttText);
        loc.Language = AppLanguage.English;
        Assert.Equal("Not measured", row.TcpRttText);

        row.UpdateStatistics(Stats(TimeSpan.FromMilliseconds(3), 2), isServiceConnected: true);
        Assert.Equal("3.00 ms (n=2)", row.TcpRttText);
    }

    [Fact]
    public void NegativeRtt_ShowsNotMeasured_NeverANegativeNumber()
    {
        // VELO-183: a negative average is not a possible measurement — the dashboard total and
        // the NIC row must show the localized "not measured" label, never a negative number.
        var loc = new LocalizationManager();
        var service = new MockServiceConnection();
        using var vm = new DashboardViewModel(new MockNicInventory(), service, loc);

        service.Push(new ServiceSnapshot
        {
            Availability = ServiceAvailability.Connected,
            Statistics = new EngineStatistics
            {
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                Strategy = "LeastConnections",
                PerNic = new[] { Stats(TimeSpan.FromTicks(-1), 1) },
                AverageTcpRtt = TimeSpan.FromMilliseconds(-1.6),
                TcpRttSamples = 9,
                Failures = Array.Empty<ConnectionFailureInfo>(),
            },
        });

        Assert.Equal("未実測", vm.TcpRttText);
        Assert.Equal("未実測", vm.Nics.Single(n => n.Name == NicName).TcpRttText);

        loc.Language = AppLanguage.English;
        Assert.Equal("Not measured", vm.TcpRttText);
        Assert.Equal("Not measured", vm.Nics.Single(n => n.Name == NicName).TcpRttText);
    }
}
