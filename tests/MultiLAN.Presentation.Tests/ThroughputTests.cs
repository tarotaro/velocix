using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Formatting;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.Throughput;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>Measured rates from cumulative counters, and the chart built from them (VELO-99).</summary>
public sealed class ThroughputTests
{
    private const string NicA = "Ethernet (Killer E3100G 2.5G)"; // candidates of MockNicInventory
    private const string NicB = "Ethernet 2 (USB 2.5GbE)";
    private const string Vpn = "Tailscale";

    private static readonly DateTimeOffset Epoch = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<string> NoVirtual = new();

    private static NicStatistics Nic(string name, long received, long sent = 0) => new()
    {
        NicName = name, LocalAddress = "192.0.2.1", InterfaceIndex = 1, BytesReceived = received, BytesSent = sent,
    };

    /// <summary>A connected snapshot at <paramref name="t"/> seconds; uptime follows t unless given.</summary>
    private static ServiceSnapshot At(double t, NicStatistics[] nics, long? uptime = null, double? serviceClock = null) => new()
    {
        Availability = ServiceAvailability.Connected,
        MonotonicTime = TimeSpan.FromSeconds(1000 + t),
        ServiceUptimeSeconds = uptime ?? (long)(100 + t),
        Statistics = new EngineStatistics
        {
            GeneratedAtUtc = Epoch.AddSeconds(serviceClock ?? t),
            Strategy = "LeastConnections",
            PerNic = nics,
            TotalBytesReceived = nics.Sum(n => n.BytesReceived),
            TotalBytesSent = nics.Sum(n => n.BytesSent),
            Failures = Array.Empty<ConnectionFailureInfo>(),
        },
    };

    private static ServiceSnapshot Down(double t) => new()
    {
        Availability = ServiceAvailability.Unavailable,
        MonotonicTime = TimeSpan.FromSeconds(1000 + t),
    };

    private static ThroughputSample? Feed(ThroughputSampler sampler, params ServiceSnapshot[] snapshots)
    {
        ThroughputSample? last = null;
        foreach (ServiceSnapshot s in snapshots) last = sampler.Add(s, NoVirtual);
        return last;
    }

    private static void AssertUnmeasured(ThroughputSample? sample)
    {
        Assert.NotNull(sample);
        Assert.Null(sample!.Total);
        Assert.Empty(sample.PerNic);
    }

    // ---- rate calculation ---------------------------------------------------------------------

    [Fact]
    public void PerNicAndTotal_AreCounterDeltasOverTheElapsedTime()
    {
        ThroughputSample sample = Feed(new ThroughputSampler(),
            At(0, new[] { Nic(NicA, 1_000, 500), Nic(NicB, 9_000) }),
            At(2, new[] { Nic(NicA, 251_000, 50_500), Nic(NicB, 134_000) }))!;

        Assert.Equal(new ThroughputRate(1_000_000, 200_000), sample.PerNic[NicA]);
        Assert.Equal(new ThroughputRate(500_000, 0), sample.PerNic[NicB]);
        Assert.Equal(new ThroughputRate(1_500_000, 200_000), sample.Total);
    }

    [Fact]
    public void UnchangedCounters_AreAMeasuredZero()
    {
        ThroughputSample sample = Feed(new ThroughputSampler(),
            At(0, new[] { Nic(NicA, 1_000) }), At(1, new[] { Nic(NicA, 1_000) }))!;

        Assert.Equal(new ThroughputRate(0, 0), sample.PerNic[NicA]);
        Assert.Equal(new ThroughputRate(0, 0), sample.Total);
    }

    [Fact]
    public void FirstSnapshot_IsUnmeasured_NotTheLifetimeTotal()
        => AssertUnmeasured(Feed(new ThroughputSampler(), At(0, new[] { Nic(NicA, 5_000_000_000) })));

    [Fact]
    public void VirtualNic_IsExcludedFromRatesAndTotal()
    {
        var sampler = new ThroughputSampler();
        var virtualNics = new HashSet<string> { Vpn };
        sampler.Add(At(0, new[] { Nic(NicA, 0), Nic(Vpn, 0) }), virtualNics);
        ThroughputSample sample = sampler.Add(At(1, new[] { Nic(NicA, 1_000), Nic(Vpn, 900) }), virtualNics)!;

        Assert.False(sample.PerNic.ContainsKey(Vpn));
        Assert.Equal(8_000, sample.Total!.Value.ReceivedBitsPerSecond);
    }

    // ---- intervals that must stay unmeasured --------------------------------------------------

    [Fact]
    public void Reconnect_DoesNotSpreadTheOutageBytesOverOneInterval()
    {
        var sampler = new ThroughputSampler();
        Feed(sampler, At(0, new[] { Nic(NicA, 0) }), At(1, new[] { Nic(NicA, 1_000) }));

        AssertUnmeasured(Feed(sampler, Down(2)));
        AssertUnmeasured(Feed(sampler, At(3, new[] { Nic(NicA, 9_000_000) })));
        Assert.Equal(8_000, Feed(sampler, At(4, new[] { Nic(NicA, 9_001_000) }))!.Total!.Value.ReceivedBitsPerSecond);
    }

    [Fact]
    public void ServiceRestart_IsUnmeasured_EvenWhenNewCountersPassedTheOldOnes()
    {
        var sampler = new ThroughputSampler();
        Feed(sampler, At(0, new[] { Nic(NicA, 1_000) }));
        AssertUnmeasured(Feed(sampler, At(1, new[] { Nic(NicA, 50_000) }, uptime: 0)));
        Assert.NotNull(Feed(sampler, At(2, new[] { Nic(NicA, 51_000) }, uptime: 1))!.Total);
    }

    [Fact]
    public void ServiceRestart_IsDetected_WhenUptimeDidNotKeepUpWithRealTime()
        => AssertUnmeasured(Feed(new ThroughputSampler(),
            At(0, new[] { Nic(NicA, 1_000) }, uptime: 1), At(4.5, new[] { Nic(NicA, 50_000) }, uptime: 2)));

    [Fact]
    public void UnknownUptime_StillMeasures()
    {
        ServiceSnapshot Old(double t, long bytes)
        {
            ServiceSnapshot s = At(t, new[] { Nic(NicA, bytes) });
            return new ServiceSnapshot { Availability = s.Availability, Statistics = s.Statistics, MonotonicTime = s.MonotonicTime };
        }
        Assert.NotNull(Feed(new ThroughputSampler(), Old(0, 0), Old(1, 1_000))!.Total);
    }

    [Theory]
    [InlineData(500, 10)] // receive counter fell
    [InlineData(2_000, 5)] // send counter fell
    public void CounterDecrease_LeavesThatNicAndTheTotalUnmeasured_ThenRecovers(long received, long sent)
    {
        var sampler = new ThroughputSampler();
        ThroughputSample sample = Feed(sampler,
            At(0, new[] { Nic(NicA, 1_000, 10), Nic(NicB, 0) }),
            At(1, new[] { Nic(NicA, received, sent), Nic(NicB, 1_000) }))!;

        Assert.False(sample.PerNic.ContainsKey(NicA));
        Assert.Equal(8_000, sample.PerNic[NicB].ReceivedBitsPerSecond);
        Assert.Null(sample.Total); // a partial sum would look like a measurement

        sample = Feed(sampler, At(2, new[] { Nic(NicA, received + 1_000, sent), Nic(NicB, 2_000) }))!;
        Assert.Equal(16_000, sample.Total!.Value.ReceivedBitsPerSecond);
    }

    [Fact]
    public void NicAppearingOrDisappearing_LeavesTheTotalUnmeasuredForThatInterval()
    {
        var sampler = new ThroughputSampler();
        NicStatistics[] one = { Nic(NicA, 0) }, two = { Nic(NicA, 0), Nic(NicB, 7_000) };

        ThroughputSample appeared = Feed(sampler, At(0, one), At(1, two))!;
        Assert.False(appeared.PerNic.ContainsKey(NicB));
        Assert.Null(appeared.Total);
        Assert.NotNull(Feed(sampler, At(2, two))!.Total);
        Assert.Null(Feed(sampler, At(3, one))!.Total);
        Assert.NotNull(Feed(sampler, At(4, one))!.Total);
    }

    [Fact]
    public void LongGapBetweenSnapshots_IsUnmeasured()
        => AssertUnmeasured(Feed(new ThroughputSampler(),
            At(0, new[] { Nic(NicA, 0) }), At(60, new[] { Nic(NicA, 60_000) })));

    [Theory]
    [InlineData(3601)] // wall clock stepped forward
    [InlineData(-3599)] // and backward
    [InlineData(1.6)]
    public void WallClockChange_IsUnmeasured(double serviceClock)
        => AssertUnmeasured(Feed(new ThroughputSampler(),
            At(0, new[] { Nic(NicA, 0) }), At(1, new[] { Nic(NicA, 1_000) }, serviceClock: serviceClock)));

    [Fact]
    public void RefreshRacingThePoll_IsSkipped_AndTheNextIntervalCoversTheWholeSpan()
    {
        var sampler = new ThroughputSampler();
        Assert.Null(Feed(sampler, At(0, new[] { Nic(NicA, 0) }), At(0.01, new[] { Nic(NicA, 1_000) })));
        Assert.Equal(16_000, Feed(sampler, At(1, new[] { Nic(NicA, 2_000) }))!.Total!.Value.ReceivedBitsPerSecond);
    }

    [Fact]
    public void ReappliedOrLateSnapshot_AddsNothing()
    {
        var sampler = new ThroughputSampler();
        ServiceSnapshot first = At(0, new[] { Nic(NicA, 0) }), second = At(1, new[] { Nic(NicA, 1_000) });
        Feed(sampler, first, second);
        Assert.Null(Feed(sampler, second));
        Assert.Null(Feed(sampler, first));
    }

    // ---- chart --------------------------------------------------------------------------------

    private static ThroughputSample Point(double t, double? bps) => new(
        TimeSpan.FromSeconds(t), bps is { } v ? new ThroughputRate(v, 0) : null, new Dictionary<string, ThroughputRate>());

    private static ThroughputChart Chart(double rangeSeconds, params ThroughputSample[] samples)
        => ThroughputChart.Build(samples, TimeSpan.FromSeconds(rangeSeconds),
            new (int, Func<ThroughputSample, double?>)[] { (ChartSeries.TotalSlot, s => s.Total?.ReceivedBitsPerSecond) });

    [Fact]
    public void Chart_BreaksTheLineAtUnmeasuredIntervals()
    {
        ThroughputChart chart = Chart(10, Point(100, 1e6), Point(105, 2e6), Point(106, null), Point(110, 0));

        Assert.Equal(2e6, chart.MaxBitsPerSecond);
        IReadOnlyList<IReadOnlyList<ChartPoint>> segments = Assert.Single(chart.Series).Segments;
        Assert.Equal(2, segments.Count);
        Assert.Equal(new[] { new ChartPoint(0, 0.5), new ChartPoint(0.5, 1) }, segments[0]);
        Assert.Equal(new[] { new ChartPoint(1, 0) }, segments[1]);
    }

    [Fact]
    public void Chart_ScalesToTheVisibleRangeOnly()
        => Assert.Equal(2e6, Chart(30, Point(0, 9e9), Point(100, 1.5e6)).MaxBitsPerSecond);

    [Fact]
    public void Chart_WithOnlyUnmeasuredSamples_HasNoData()
    {
        Assert.False(Chart(30, Point(0, null), Point(1, null)).HasData);
        Assert.False(Chart(30).HasData);
    }

    [Theory]
    [InlineData(0, 1e6)]
    [InlineData(1.2e6, 2e6)]
    [InlineData(4.7e9, 5e9)]
    [InlineData(5.1e9, 1e10)]
    public void AxisMaximum_IsRoundedUp(double peak, double expected)
        => Assert.Equal(expected, ThroughputChart.NiceCeiling(peak));

    [Theory]
    [InlineData(0, "0 bps")]
    [InlineData(943_200_000, "943.20 Mbps")]
    [InlineData(4_746_000_000, "4.75 Gbps")]
    public void BitRate_Formatting(double bps, string expected) => Assert.Equal(expected, DisplayFormat.BitRate(bps));

    // ---- dashboard ----------------------------------------------------------------------------

    private static (DashboardViewModel, MockServiceConnection, LocalizationManager) Dashboard()
    {
        var service = new MockServiceConnection(ServiceSnapshot.Unavailable());
        var loc = new LocalizationManager(AppLanguage.English);
        // Snapshots here use a synthetic clock, so the initial one must not be in its future.
        service.Push(Down(-1));
        return (new DashboardViewModel(new MockNicInventory(), service, loc), service, loc);
    }

    [Fact]
    public void Dashboard_ShowsPerNicAndTotal_ExcludesVirtual_AndClearsOnDisconnect()
    {
        (DashboardViewModel vm, MockServiceConnection service, LocalizationManager loc) = Dashboard();
        using var _ = vm;
        string vpnName = vm.Nics.Single(n => n.Nic.IsVirtual).Name;
        NicRowViewModel a = vm.Nics.Single(n => n.Name == NicA);

        service.Push(At(0, new[] { Nic(NicA, 0), Nic(NicB, 0), Nic(vpnName, 0) }));
        Assert.Equal("Not measured", a.MeasuredThroughputText);
        Assert.Equal("Not measured", vm.Throughput.TotalReceivedText);

        service.Push(At(1, new[] { Nic(NicA, 250_000_000), Nic(NicB, 125_000_000, 125_000), Nic(vpnName, 99_000_000) }));
        Assert.Equal("Received 2.00 Gbps / Sent 0 bps", a.MeasuredThroughputText);
        Assert.Equal("2.5 Gbps", a.ReportedLinkSpeedText);
        Assert.Equal("Not measured", vm.Nics.Single(n => n.Nic.IsVirtual).MeasuredThroughputText);
        Assert.Equal("3.00 Gbps", vm.Throughput.TotalReceivedText);
        Assert.Equal("1.00 Mbps", vm.Throughput.TotalSentText);
        Assert.Equal(new[] { ChartSeries.TotalSlot, 0, 1 }, vm.Throughput.Legend.Select(l => l.Slot));
        Assert.True(vm.Throughput.HasData);

        // Rebuilding the rows keeps the reading and must not add a sample.
        int samples = vm.Throughput.History.Count;
        vm.Refresh();
        Assert.Equal(samples, vm.Throughput.History.Count);
        a = vm.Nics.Single(n => n.Name == NicA);
        Assert.StartsWith("Received 2.00 Gbps", a.MeasuredThroughputText);

        loc.Language = AppLanguage.Japanese;
        Assert.Equal("受信 2.00 Gbps / 送信 0 bps", a.MeasuredThroughputText);
        Assert.Equal("1 分前", vm.Throughput.RangeStartText);

        service.Push(Down(2));
        Assert.Equal("未実測", a.MeasuredThroughputText);
        Assert.Equal("未実測", vm.Throughput.TotalReceivedText);
        Assert.True(vm.Throughput.HasData); // the measured past stays on the chart
    }

    [Fact]
    public void VirtualNic_KnownOnlyToTheService_IsExcluded()
    {
        (DashboardViewModel vm, MockServiceConnection service, _) = Dashboard();
        using var __ = vm;
        ServiceSnapshot WithServiceNics(ServiceSnapshot s) => new()
        {
            Availability = s.Availability, Statistics = s.Statistics, MonotonicTime = s.MonotonicTime,
            ServiceNics = new[] { new IpcNicInfo { Name = "wg0", Description = "WireGuard", IsCandidate = false, IsVirtual = true } },
        };
        service.Push(WithServiceNics(At(0, new[] { Nic(NicA, 0), Nic("wg0", 0) })));
        service.Push(WithServiceNics(At(1, new[] { Nic(NicA, 125_000), Nic("wg0", 125_000) })));

        Assert.Equal("1.00 Mbps", vm.Throughput.TotalReceivedText);
    }

    [Fact]
    public void Ranges_CoverThirtySecondsToTenMinutes_AndHistoryIsBounded()
    {
        (DashboardViewModel vm, MockServiceConnection service, _) = Dashboard();
        using var __ = vm;
        Assert.Equal(new double[] { 30, 60, 300, 600 }, vm.Throughput.Ranges.Select(r => r.Range.TotalSeconds));

        for (int t = 0; t <= 700; t++)
            service.Push(At(t, new[] { Nic(NicA, t * 1_000L) }));
        Assert.Equal(601, vm.Throughput.History.Count);

        vm.Throughput.SelectedRange = vm.Throughput.Ranges[0];
        ChartSeries total = vm.Throughput.ReceivedChart.Series.Single(s => s.Slot == ChartSeries.TotalSlot);
        Assert.Equal(31, Assert.Single(total.Segments).Count);
    }

    [Fact]
    public void DefaultPollInterval_IsOneSecond()
        => Assert.Equal(TimeSpan.FromSeconds(1), new IpcServiceConnectionOptions().PollInterval);
}
