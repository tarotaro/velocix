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
    private const string TotalLabel = "Total (sum of physical NICs)";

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
        TimestampUtc = Epoch.AddSeconds(t),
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
        TimestampUtc = Epoch.AddSeconds(t),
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

    [Fact]
    public void Inspect_SelectsTheVisibleIntervalAndDirection()
    {
        using var vm = new ThroughputViewModel(new LocalizationManager(AppLanguage.English));
        vm.SelectedRange = vm.Ranges[0]; // 30 seconds
        vm.Update(At(0, [Nic(NicA, 0)]), NoVirtual);
        vm.Update(At(1, [Nic(NicA, 100, 200)]), NoVirtual);
        vm.Update(Down(29), NoVirtual);
        vm.Update(At(30, [Nic(NicA, 100, 200)]), NoVirtual);
        vm.Update(At(31, [Nic(NicA, 100, 200)]), NoVirtual);

        Assert.Null(ThroughputChart.Empty.Inspect(0.5));
        Assert.Null(vm.ReceivedChart.Inspect(-0.01));
        Assert.Null(vm.ReceivedChart.Inspect(1.01));
        Assert.Null(vm.ReceivedChart.Inspect(double.NaN));
        Assert.Null(vm.ReceivedChart.Inspect(0.5)); // no sample covering this gap

        ChartInspection oldest = Assert.IsType<ChartInspection>(vm.ReceivedChart.Inspect(0));
        Assert.Equal(Epoch.AddSeconds(1), oldest.TimestampUtc);
        Assert.Equal(new[] { TotalLabel, NicA }, oldest.Values.Select(v => v.Name));
        Assert.All(oldest.Values, v => Assert.Equal(800, v.BitsPerSecond));
        Assert.All(vm.SentChart.Inspect(0)!.Values, v => Assert.Equal(1600, v.BitsPerSecond));

        ChartInspection missing = Assert.IsType<ChartInspection>(vm.ReceivedChart.Inspect(29.0 / 30));
        Assert.Equal(Epoch.AddSeconds(30), missing.TimestampUtc);
        Assert.All(missing.Values, v => Assert.Null(v.BitsPerSecond));
        ChartInspection latest = Assert.IsType<ChartInspection>(vm.ReceivedChart.Inspect(0.99));
        Assert.Equal(1, latest.X);
        Assert.Equal(Epoch.AddSeconds(31), latest.TimestampUtc);
        Assert.All(latest.Values, v => Assert.Equal(0, v.BitsPerSecond));

        vm.Update(At(32, [Nic(NicA, 15)]), NoVirtual); // counter reset
        Assert.Null(vm.ReceivedChart.Inspect(0));
        Assert.All(vm.ReceivedChart.Inspect(1)!.Values, v => Assert.Null(v.BitsPerSecond));
        vm.SelectedRange = vm.Ranges[1]; // 1 minute
        Assert.Equal(Epoch.AddSeconds(1), vm.ReceivedChart.Inspect(29.0 / 60)!.TimestampUtc);
    }

    [Fact]
    public void Inspect_AggregatesMeasuredTimeAndLeavesEmptyBucketsUnmeasured()
    {
        using var vm = new ThroughputViewModel(new LocalizationManager(AppLanguage.English));
        vm.SelectedRange = vm.Ranges[4]; // 1 hour, 5 seconds per bucket
        vm.Update(At(0, [Nic(NicA, 0), Nic(NicB, 0)]), NoVirtual);
        vm.Update(At(4, [Nic(NicA, 100), Nic(NicB, 0)]), NoVirtual);
        vm.Update(Down(15), NoVirtual);
        vm.Update(At(16, [Nic(NicA, 200), Nic(NicB, 50)]), NoVirtual);
        vm.Update(At(17, [Nic(NicA, 300), Nic(NicB, 25)]), NoVirtual);

        ThroughputChart chart = vm.ReceivedChart;
        Assert.Equal(TimeSpan.FromSeconds(5), chart.BucketLength);
        double AtSecond(int second) => (second - 17 + 3600) / 3600.0;
        Assert.Null(chart.Inspect(AtSecond(7)));

        ChartInspection older = Assert.IsType<ChartInspection>(chart.Inspect(AtSecond(3)));
        Assert.Equal(AtSecond(5), older.X);
        Assert.Equal(Epoch.AddSeconds(5), older.TimestampUtc);
        Assert.Equal(new ChartInspectionValue(TotalLabel, 200, true), older.Values[0]);
        Assert.Equal(new ChartInspectionValue(NicB, 0, true), older.Values[2]);

        ChartInspection latest = Assert.IsType<ChartInspection>(chart.Inspect(1));
        Assert.Equal(new ChartInspectionValue(TotalLabel, null, false), latest.Values[0]);
        Assert.Equal(new ChartInspectionValue(NicA, 800, true), latest.Values[1]);
        Assert.Equal(new ChartInspectionValue(NicB, null, false), latest.Values[2]);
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
    public void NegativeUptime_LeavesGapsUntilTwoValidSnapshots()
    {
        var sampler = new ThroughputSampler();
        ThroughputSample? Next(int t, long uptime) => sampler.Add(
            At(t, new[] { Nic(NicA, t * 100, t * 10) }, uptime), NoVirtual);

        Next(0, 10);
        AssertUnmeasured(Next(1, -2));
        AssertUnmeasured(Next(2, -1));
        AssertUnmeasured(Next(3, 0));

        var recovered = Next(4, 1)!;
        var expected = new ThroughputRate(800, 80);
        Assert.Equal(expected, recovered.Total);
        Assert.Equal(expected, recovered.PerNic[NicA]);
    }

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

    // ---- negative cumulative byte counts (VELO-184) ------------------------------------------------

    [Theory]
    [InlineData(-1L, 0L, 0L, 0L)] // receive -1 → 0 would still difference as one byte
    [InlineData(-1_000L, 500L, 0L, 0L)] // receive: negative → positive
    [InlineData(0L, 0L, -1L, 0L)] // send -1 → 0
    [InlineData(0L, 0L, -1_000L, 500L)] // send: negative → positive
    public void NegativePreviousCounter_LeavesThatNicAndTheTotalUnmeasured_ThenRecovers(
        long previousReceived, long currentReceived, long previousSent, long currentSent)
    {
        var sampler = new ThroughputSampler();
        ThroughputSample sample = Feed(sampler,
            At(0, new[] { Nic(NicA, previousReceived, previousSent), Nic(NicB, 0) }),
            At(1, new[] { Nic(NicA, currentReceived, currentSent), Nic(NicB, 1_000) }))!;

        Assert.False(sample.PerNic.ContainsKey(NicA));
        Assert.Equal(8_000, sample.PerNic[NicB].ReceivedBitsPerSecond); // the healthy NIC keeps its rate
        Assert.Null(sample.Total); // its interval is missing, so the sum is incomplete

        sample = Feed(sampler,
            At(2, new[] { Nic(NicA, currentReceived + 1_000, currentSent + 100), Nic(NicB, 2_000) }))!;
        Assert.Equal(new ThroughputRate(8_000, 800), sample.PerNic[NicA]); // measured again from the valid baseline
        Assert.Equal(new ThroughputRate(8_000, 0), sample.PerNic[NicB]);
        Assert.Equal(new ThroughputRate(16_000, 800), sample.Total);
    }

    [Fact]
    public void ExtremeCounters_WhoseDifferenceWouldOverflow_AreNotMeasured()
    {
        var sampler = new ThroughputSampler();
        // One NIC row only: the test helper's TotalBytes sum would itself overflow on two.
        ThroughputSample sample = Feed(sampler,
            At(0, new[] { Nic(NicA, long.MinValue) }),
            At(1, new[] { Nic(NicA, long.MaxValue) }))!;

        // Unchecked, long.MaxValue - long.MinValue wraps to -1: a negative "rate" would be
        // reported as if measured. The interval must be missing instead.
        Assert.Empty(sample.PerNic);
        Assert.Null(sample.Total);
    }

    [Fact]
    public void NegativeCountersOnBothEnds_AreNotMeasured_UntilAValidReadingReplacesThem()
    {
        var sampler = new ThroughputSampler();

        // -5 → -3 grows, but both readings are invalid: no rate may come out of them.
        AssertUnmeasured(Feed(sampler, At(0, new[] { Nic(NicA, -5) }), At(1, new[] { Nic(NicA, -3) })));

        // The next reading is valid, but its interval still starts at the invalid one.
        AssertUnmeasured(Feed(sampler, At(2, new[] { Nic(NicA, 0) })));

        // From the now-valid baseline, measurement resumes.
        ThroughputSample sample = Feed(sampler, At(3, new[] { Nic(NicA, 1_000) }))!;
        Assert.Equal(new ThroughputRate(8_000, 0), sample.Total);
    }

    [Fact]
    public void NegativeCurrentCounter_IsNotMeasured_NeitherIsTheIntervalStartingFromIt()
    {
        var sampler = new ThroughputSampler();
        Feed(sampler, At(0, new[] { Nic(NicA, 1_000), Nic(NicB, 0) }));

        // A valid reading followed by an invalid one: a counter decrease today, and it stays
        // unmeasured as a negative one.
        ThroughputSample sample = Feed(sampler, At(1, new[] { Nic(NicA, -1), Nic(NicB, 1_000) }))!;
        Assert.False(sample.PerNic.ContainsKey(NicA));
        Assert.Equal(8_000, sample.PerNic[NicB].ReceivedBitsPerSecond);
        Assert.Null(sample.Total);

        // The interval starting at the negative reading is unmeasured too, on either end.
        sample = Feed(sampler, At(2, new[] { Nic(NicA, 0), Nic(NicB, 2_000) }))!;
        Assert.False(sample.PerNic.ContainsKey(NicA));
        Assert.Equal(8_000, sample.PerNic[NicB].ReceivedBitsPerSecond);
        Assert.Null(sample.Total);

        sample = Feed(sampler, At(3, new[] { Nic(NicA, 1_000), Nic(NicB, 3_000) }))!;
        Assert.Equal(new ThroughputRate(8_000, 0), sample.PerNic[NicA]);
        Assert.Equal(new ThroughputRate(16_000, 0), sample.Total);
    }

    [Fact]
    public void ZeroCounters_AreStillAMeasuredZero_NotMissing()
    {
        var sampler = new ThroughputSampler();
        ThroughputSample sample = Feed(sampler,
            At(0, new[] { Nic(NicA, 0), Nic(NicB, 0) }),
            At(1, new[] { Nic(NicA, 0), Nic(NicB, 0) }))!;

        Assert.Equal(new ThroughputRate(0, 0), sample.PerNic[NicA]);
        Assert.Equal(new ThroughputRate(0, 0), sample.PerNic[NicB]);
        Assert.Equal(new ThroughputRate(0, 0), sample.Total); // a real zero, never "missing"
    }

    [Fact]
    public void EveryNicNegative_LeavesTheTotalUnmeasured_NotZero()
    {
        var sampler = new ThroughputSampler();
        ThroughputSample sample = Feed(sampler,
            At(0, new[] { Nic(NicA, -1), Nic(NicB, -2) }),
            At(1, new[] { Nic(NicA, 0), Nic(NicB, 0) }))!;

        Assert.Empty(sample.PerNic);
        Assert.Null(sample.Total); // nothing was measured: an incomplete sum, not 0 bps
        Assert.Equal(TimeSpan.Zero, sample.Duration);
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

    [Theory]
    [InlineData(false)] // no NIC rows at all
    [InlineData(true)] // only a virtual NIC, with traffic
    public void NoPhysicalNic_IsUnmeasured_NotZero_AndMeasuringResumesWhenOneReturns(bool withVpn)
    {
        var sampler = new ThroughputSampler();
        var virtualNics = new HashSet<string> { Vpn };
        ThroughputSample? Add(double t, params NicStatistics[] physical) => sampler.Add(
            At(t, withVpn ? physical.Append(Nic(Vpn, (long)(t * 1_000))).ToArray() : physical), virtualNics);

        AssertUnmeasured(Add(0));
        for (int t = 1; t <= 3; t++)
        {
            ThroughputSample? empty = Add(t);
            AssertUnmeasured(empty);
            Assert.Equal(TimeSpan.Zero, empty!.Duration);
        }

        AssertUnmeasured(Add(4, Nic(NicA, 5_000_000))); // its earlier bytes are not this interval's
        Assert.Equal(new ThroughputRate(8_000, 0), Add(5, Nic(NicA, 5_001_000))!.Total);
        Assert.Equal(new ThroughputRate(0, 0), Add(6, Nic(NicA, 5_001_000))!.Total); // idle NIC: a real zero

        AssertUnmeasured(Add(7)); // the NIC left
        AssertUnmeasured(Add(8));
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
    public void Dashboard_WithoutAnyPhysicalNic_ShowsNotMeasured_AndBreaksTheLine()
    {
        (DashboardViewModel vm, MockServiceConnection service, _) = Dashboard();
        using var __ = vm;
        string vpnName = vm.Nics.Single(n => n.Nic.IsVirtual).Name;

        service.Push(At(0, new[] { Nic(vpnName, 0) }));
        service.Push(At(1, new[] { Nic(vpnName, 1_000) }));
        Assert.Equal("Not measured", vm.Throughput.TotalReceivedText); // also shown by the mini monitor
        Assert.Equal("Not measured", vm.Throughput.TotalSentText);
        Assert.False(vm.Throughput.HasData);

        service.Push(At(2, new[] { Nic(NicA, 0) }));
        service.Push(At(3, new[] { Nic(NicA, 0) }));
        Assert.Equal("0 bps", vm.Throughput.TotalReceivedText);

        service.Push(At(4, Array.Empty<NicStatistics>()));
        service.Push(At(5, Array.Empty<NicStatistics>()));
        Assert.Equal("Not measured", vm.Throughput.TotalReceivedText);

        service.Push(At(6, new[] { Nic(NicA, 0) }));
        service.Push(At(7, new[] { Nic(NicA, 125_000) }));
        Assert.Equal("1.00 Mbps", vm.Throughput.TotalReceivedText);
        Assert.Equal(2, vm.Throughput.ReceivedChart.Series.Single(s => s.Slot == ChartSeries.TotalSlot).Segments.Count);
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
    public void Ranges_CoverThirtySecondsToTwentyFourHours_AndIndividualSamplesAreBounded()
    {
        (DashboardViewModel vm, MockServiceConnection service, _) = Dashboard();
        using var __ = vm;
        Assert.Equal(new double[] { 30, 60, 300, 600, 3600, 21600, 86400 }, vm.Throughput.Ranges.Select(r => r.Range.TotalSeconds));

        for (int t = 0; t <= 700; t++)
            service.Push(At(t, new[] { Nic(NicA, t * 1_000L) }));
        Assert.Equal(601, vm.Throughput.History.Count);

        vm.Throughput.SelectedRange = vm.Throughput.Ranges[0];
        ChartSeries total = vm.Throughput.ReceivedChart.Series.Single(s => s.Slot == ChartSeries.TotalSlot);
        Assert.Equal(31, Assert.Single(total.Segments).Count);
    }

    // ---- update interval ----------------------------------------------------------------------

    [Fact]
    public void SlowUpdateInterval_IsStillMeasured_ButAStallIsNot()
    {
        var sampler = new ThroughputSampler();
        sampler.SetUpdateInterval(TimeSpan.FromSeconds(10));
        Assert.Equal(800, Feed(sampler, At(0, new[] { Nic(NicA, 0) }), At(10, new[] { Nic(NicA, 1_000) }))!.Total!.Value.ReceivedBitsPerSecond);
        AssertUnmeasured(Feed(sampler, At(36, new[] { Nic(NicA, 2_000) })));

        sampler.SetUpdateInterval(TimeSpan.FromSeconds(0.5));
        Assert.Equal(16_000, Feed(sampler, At(36.5, new[] { Nic(NicA, 3_000) }))!.Total!.Value.ReceivedBitsPerSecond);
        AssertUnmeasured(Feed(sampler, At(42, new[] { Nic(NicA, 4_000) })));
    }

    // ---- 24-hour history ----------------------------------------------------------------------

    private static ThroughputSample Measured(double t, double seconds, double? a, double? b = null)
    {
        var nics = new Dictionary<string, ThroughputRate>();
        if (a is { } x) nics[NicA] = new ThroughputRate(x, 0);
        if (b is { } y) nics[NicB] = new ThroughputRate(y, 0);
        return new ThroughputSample(TimeSpan.FromSeconds(t), a is null ? null : new ThroughputRate(a.Value + (b ?? 0), 0), nics)
        {
            Duration = a is null && b is null ? TimeSpan.Zero : TimeSpan.FromSeconds(seconds),
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0.25)] // the fastest the sampler accepts
    public void History_OverTwentyFiveHours_StaysBounded_AndCoversTheLastTwentyFour(double interval)
    {
        var history = new ThroughputHistory();
        const double end = 25 * 3600;
        for (double t = 0; t <= end; t += interval) history.Add(Measured(t, interval, 1e6));

        Assert.InRange(history.Count, 1, ThroughputHistory.MaxRawSamples + 3 * (ThroughputHistory.BucketsPerRange + 2));
        Assert.Equal(end - 600, history.Raw[0].Time.TotalSeconds);
        foreach (double hours in new double[] { 1, 6, 24 })
        {
            IReadOnlyList<ThroughputSample> samples = history.For(TimeSpan.FromHours(hours));
            Assert.InRange(samples.Count, ThroughputHistory.BucketsPerRange, ThroughputHistory.BucketsPerRange + 2);
            double bucket = hours * 3600 / ThroughputHistory.BucketsPerRange;
            Assert.InRange(samples[0].Time.TotalSeconds, end - hours * 3600, end - hours * 3600 + bucket);
            Assert.Equal(end, samples[^1].Time.TotalSeconds); // the unfinished bucket is included
            Assert.All(samples, s => Assert.Equal(1e6, s.Total!.Value.ReceivedBitsPerSecond, 3));
        }
    }

    [Fact]
    public void LongRange_AveragesByMeasuredTime()
    {
        var history = new ThroughputHistory();
        history.Add(Measured(1, 1, 8e6));
        history.Add(Measured(4, 3, 0));
        ThroughputSample point = Assert.Single(history.For(TimeSpan.FromHours(24)));
        Assert.Equal(2e6, point.Total!.Value.ReceivedBitsPerSecond, 3);
        Assert.False(point.IsTotalPartial);
    }

    [Fact]
    public void LongRange_WithUnmeasuredTime_KeepsTheMeasuredAverage_ButMarksItPartial()
    {
        var history = new ThroughputHistory();
        history.Add(Measured(1, 1, 4e6, 1e6));
        history.Add(Measured(2, 1, null, 1e6)); // NIC A (and so the total) not measured
        history.Add(Measured(3, 1, 4e6, 1e6));
        ThroughputSample point = Assert.Single(history.For(TimeSpan.FromHours(24)));

        Assert.Equal(4e6, point.PerNic[NicA].ReceivedBitsPerSecond, 3); // not diluted to 2.67e6
        Assert.Equal(5e6, point.Total!.Value.ReceivedBitsPerSecond, 3);
        Assert.True(point.IsTotalPartial);
        Assert.Equal(new[] { NicA }, point.PartialNics);
    }

    [Fact]
    public void LongRange_BucketWithoutAnyMeasurement_StaysUnmeasured()
    {
        var history = new ThroughputHistory();
        history.Add(Measured(1, 1, null));
        ThroughputSample point = Assert.Single(history.For(TimeSpan.FromHours(24)));
        Assert.Null(point.Total);
        Assert.Empty(point.PerNic);
        Assert.False(point.IsTotalPartial);
    }

    [Fact]
    public void Chart_DrawsAPartialPointSeparately()
    {
        ThroughputSample[] samples = Enumerable.Range(0, 5).Select(t => Point(t, 1e6) with { IsTotalPartial = t == 2 }).ToArray();
        ThroughputChart chart = ThroughputChart.Build(samples, TimeSpan.FromSeconds(4),
            new (int, Func<ThroughputSample, double?>)[] { (ChartSeries.TotalSlot, s => s.Total?.ReceivedBitsPerSecond) },
            (s, _) => s.IsTotalPartial);
        Assert.Equal(new[] { 2, 1, 2 }, Assert.Single(chart.Series).Segments.Select(s => s.Count));
    }

    [Fact]
    public void Dashboard_TwentyFourHourRange_ShowsRestartAndCounterDecreaseAsBreaks()
    {
        (DashboardViewModel vm, MockServiceConnection service, _) = Dashboard();
        using var __ = vm;
        vm.Throughput.SelectedRange = vm.Throughput.Ranges[^1];
        Assert.Equal(TimeSpan.FromHours(24), vm.Throughput.SelectedRange.Range);
        Assert.Contains("120 seconds", vm.Throughput.ResolutionText);

        const int restart = 3600, end = 7200;
        for (int t = 0; t <= end; t++)
        {
            int up = t < restart ? t : t - restart;
            service.Push(At(t, new[] { Nic(NicA, up * 125_000L) }, uptime: up));
        }

        ChartSeries total = vm.Throughput.ReceivedChart.Series.Single(s => s.Slot == ChartSeries.TotalSlot);
        Assert.True(total.Segments.Count >= 3, $"{total.Segments.Count} segment(s)"); // before, the restart's point, after
        Assert.InRange(total.Segments.Sum(s => s.Count), 60, 62);
        Assert.All(total.Segments.SelectMany(s => s), p => Assert.Equal(1, p.Y, 6)); // 1 Mbps throughout, no spike or dip

        vm.Throughput.SelectedRange = vm.Throughput.Ranges[0];
        Assert.Empty(vm.Throughput.ResolutionText);
    }

    // ---- release of NICs that left the history (VELO-136) ---------------------------------------

    private const int Minute = 60, Hour = 3600, Day = 24 * Hour;

    /// <summary>A view model fed one snapshot per minute, on the 24-hour range.</summary>
    private static ThroughputViewModel MinuteFed()
    {
        var vm = new ThroughputViewModel(new LocalizationManager(AppLanguage.English));
        vm.SetUpdateInterval(TimeSpan.FromMinutes(1));
        vm.SelectedRange = vm.Ranges[^1];
        return vm;
    }

    /// <summary>Feeds the minutes from..to (inclusive); each NIC receives 8 and sends 4 kbps.</summary>
    private static void Run(ThroughputViewModel vm, int from, int to, params string[] nics)
    {
        for (int t = from; t <= to; t += Minute)
            vm.Update(At(t, nics.Select(n => Nic(n, t * 1_000L, t * 500L)).ToArray()), NoVirtual);
    }

    /// <summary>The color slot of each NIC shown, after checking that legend and both charts agree.</summary>
    private static Dictionary<string, int> Slots(ThroughputViewModel vm)
    {
        ThroughputLegendItem[] nics = vm.Legend.Where(l => l.Slot != ChartSeries.TotalSlot).ToArray();
        Assert.Equal(nics.Length, nics.Select(n => n.Slot).Distinct().Count());
        foreach (ThroughputChart chart in new[] { vm.ReceivedChart, vm.SentChart })
        {
            ChartSeries[] lines = chart.Series.Where(s => s.Slot != ChartSeries.TotalSlot).ToArray();
            Assert.Equal(nics.Select(n => n.Slot), lines.Select(s => s.Slot));
            Assert.All(lines, s => Assert.NotEmpty(s.Segments));
        }
        return nics.ToDictionary(n => n.Name, n => n.Slot);
    }

    [Fact]
    public void Nic_KeepsItsColorWhileInTheHistory_AndFreesItAfterTwentyFourHours()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);
        Run(vm, Hour + Minute, 2 * Hour, NicA);
        Run(vm, 2 * Hour + Minute, Day, NicA, "C"); // B is gone but still on the chart
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1, ["C"] = 2 }, Slots(vm));

        // B was last measured at 1 h, in the point that covers up to 1 h + 2 min.
        Run(vm, Day + Minute, Day + Hour - Minute, NicA, "C");
        Assert.Equal(1, Slots(vm)[NicB]);
        Run(vm, Day + Hour, Day + Hour + 4 * Minute, NicA, "C");
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, ["C"] = 2 }, Slots(vm)); // C is not renumbered

        // The freed color goes to the next new NIC, on both charts.
        Run(vm, Day + Hour + 5 * Minute, Day + 2 * Hour, NicA, "C", "D");
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, ["D"] = 1, ["C"] = 2 }, Slots(vm));
    }

    [Fact]
    public void NewlyMeasuredNics_ReuseSlotsExpiringInTheSameUpdate()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Minute, "Old A", "Old B", "Survivor");
        vm.SelectedRange = vm.Ranges[0];
        Run(vm, 2 * Minute, Day, "Survivor");
        // Establish counters for both newcomers. The old bucket is exactly 24 h old.
        Run(vm, Day + Minute, Day + Minute, "Survivor", "New A", "New B");
        vm.SelectedRange = vm.Ranges[^1];
        Assert.Equal(2, Slots(vm)["Survivor"]);

        Run(vm, Day + 2 * Minute, Day + 2 * Minute, "Survivor", "New A", "New B");
        var slots = Slots(vm);
        Assert.Equal(3, slots.Count);
        Assert.Equal(2, slots["Survivor"]);
        Assert.Equal(new[] { 0, 1 }, new[] { slots["New A"], slots["New B"] }.Order());
    }

    [Fact]
    public void ShortRange_HidesAnAbsentNic_ButDoesNotReleaseItsColor()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);
        vm.SelectedRange = vm.Ranges[3]; // 10 minutes
        Run(vm, Hour + Minute, 3 * Hour, NicB);
        Assert.Equal(new Dictionary<string, int> { [NicB] = 1 }, Slots(vm));

        Run(vm, 3 * Hour + Minute, 4 * Hour, NicB, "C"); // must not get A's color
        Assert.Equal(new Dictionary<string, int> { [NicB] = 1, ["C"] = 2 }, Slots(vm));
        vm.SelectedRange = vm.Ranges[^1];
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1, ["C"] = 2 }, Slots(vm));
    }

    [Fact]
    public void ReappearingNic_KeepsItsColorWithinTwentyFourHours_AndIsANewNicAfterwards()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);
        Run(vm, Hour + Minute, 20 * Hour, NicB);
        Run(vm, 20 * Hour + Minute, 21 * Hour, NicA, NicB);
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));

        // The return restarted A's 24 hours: they now end at 45 h.
        Run(vm, 21 * Hour + Minute, 44 * Hour, NicB);
        Assert.Equal(0, Slots(vm)[NicA]);
        Run(vm, 44 * Hour + Minute, 46 * Hour, NicB);
        Assert.Equal(new Dictionary<string, int> { [NicB] = 1 }, Slots(vm));

        Run(vm, 46 * Hour + Minute, 47 * Hour, NicB, "C");
        Run(vm, 47 * Hour + Minute, 48 * Hour, NicA, NicB, "C");
        Assert.Equal(new Dictionary<string, int> { ["C"] = 0, [NicB] = 1, [NicA] = 2 }, Slots(vm));
    }

    [Fact]
    public void Nics_AreReleased_WhileTheServiceIsDown()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);
        for (int t = Hour + Minute; t <= Day + 2 * Hour; t += Minute) vm.Update(Down(t), NoVirtual);
        Assert.Empty(Slots(vm));

        Run(vm, Day + 2 * Hour + Minute, Day + 3 * Hour, "C");
        Assert.Equal(new Dictionary<string, int> { ["C"] = 0 }, Slots(vm));
    }

    [Fact]
    public void ReplacingANicEveryHour_ForThirtyDays_KeepsOnlyTheLastDaysNics()
    {
        using ThroughputViewModel vm = MinuteFed();
        for (int hour = 0; hour < 30 * 24; hour++)
        {
            vm.SelectedRange = vm.Ranges[0]; // only to keep the test fast: less to draw per update
            Run(vm, hour * Hour, (hour + 1) * Hour - Minute, NicA, $"USB {hour}");
            vm.SelectedRange = vm.Ranges[^1];
            Dictionary<string, int> slots = Slots(vm);
            Assert.Equal(0, slots[NicA]);
            // One per hour, plus the one leaving; slots are reused rather than counted up.
            Assert.InRange(slots.Count, 1, 1 + 25);
            Assert.InRange(slots.Values.Max(), 0, 25);
        }
        Assert.DoesNotContain("USB 0", Slots(vm).Keys);
    }

    [Fact]
    public void HistoryNicNames_CoverTheUnfinishedPoint_AndForgetAfterTwentyFourHours()
    {
        var history = new ThroughputHistory();
        Assert.Empty(history.NicNames());
        history.Add(Measured(1, 1, 1e6));
        Assert.Equal(new[] { NicA }, history.NicNames());
        history.Add(Measured(200, 1, null, 1e6));
        Assert.Equal(new[] { NicA, NicB }.ToHashSet(), history.NicNames());

        history.Add(Measured(1 + Day, 1, null, 1e6)); // A's point is exactly 24 hours old: still drawn
        Assert.Contains(NicA, history.NicNames());
        history.Add(Measured(2 + Day, 1, null, 1e6));
        Assert.Equal(new[] { NicB }, history.NicNames());
    }

    [Fact]
    public void DefaultPollInterval_IsOneSecond()
        => Assert.Equal(TimeSpan.FromSeconds(1), new IpcServiceConnectionOptions().PollInterval);

    // ---- VELO-153 + VELO-136 integration: unmeasured spans and the 24-hour boundary ------------

    /// <summary>The largest time gap between two consecutive segments of one line, as a range fraction.</summary>
    private static double MaxSegmentGap(ChartSeries line)
    {
        double gap = 0;
        for (int i = 1; i < line.Segments.Count; i++)
            gap = Math.Max(gap, line.Segments[i][0].X - line.Segments[i - 1][^1].X);
        return gap;
    }

    private static ChartSeries Line(ThroughputChart chart, int slot)
        => chart.Series.Single(s => s.Slot == slot);

    [Fact]
    public void UnmeasuredSpanAcrossTheTwentyFourHourBoundary_ReleasesSlots_AndTheReturnedNicTakesAFreeOne()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));

        // Every physical NIC row disappears — now and then only the virtual NIC, with
        // traffic. The span is unmeasured (VELO-153), while the history still holds both
        // NICs, so their colors are not released early (VELO-136).
        var vpnOnly = new HashSet<string> { Vpn };
        for (int t = Hour + Minute; t <= 12 * Hour; t += Minute)
        {
            bool onlyVpn = t % (5 * Minute) == 0;
            vm.Update(onlyVpn ? At(t, new[] { Nic(Vpn, t * 1_000L) }) : At(t, Array.Empty<NicStatistics>()),
                onlyVpn ? vpnOnly : NoVirtual);
        }
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));
        Assert.Equal("Not measured", vm.TotalReceivedText);
        Assert.True(vm.HasData); // the measured past stays on the chart

        // The span runs to the boundary: the last bucket holding A and B (up to Hour + 2 min)
        // is exactly the last one the 24-hour history keeps at Day + Hour + 1 min.
        for (int t = 12 * Hour + Minute; t <= Day + Hour + Minute; t += Minute)
            vm.Update(At(t, Array.Empty<NicStatistics>()), NoVirtual);
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));
        // The total line ends at the last measured bucket — no zero bridging the whole span —
        // and that bucket still holds the undiluted total: the unmeasured sample at Hour + 1 min
        // contributes no time, so the bucket average is the full 16 kbps, not half of it.
        ChartSeries total = Line(vm.ReceivedChart, ChartSeries.TotalSlot);
        Assert.True(total.Segments[^1][^1].X < 0.01);
        Assert.InRange(total.Segments[^1][^1].Y * vm.ReceivedChart.MaxBitsPerSecond, 15_000, 17_000);

        // One update past the boundary releases both slots. C's first snapshot only
        // re-establishes its counters, so nothing is measurable yet.
        vm.Update(At(Day + Hour + 2 * Minute, new[] { Nic("C", (long)(Day + Hour + 2 * Minute) * 1_000) }), NoVirtual);
        Assert.Empty(Slots(vm));
        vm.Update(At(Day + Hour + 3 * Minute, new[] { Nic("C", (long)(Day + Hour + 3 * Minute) * 1_000) }), NoVirtual);
        Assert.Equal(new Dictionary<string, int> { ["C"] = 0 }, Slots(vm)); // the freed color goes to C

        // A returns far beyond its 24 hours: a new NIC, so it takes the next free slot
        // instead of its old one. The first interval back is unmeasured; the second is
        // the real zero of unchanged counters, not missing data.
        vm.Update(At(Day + Hour + 4 * Minute,
            new[] { Nic("C", (long)(Day + Hour + 4 * Minute) * 1_000), Nic(NicA, 3_600_000) }), NoVirtual);
        Assert.Equal(new Dictionary<string, int> { ["C"] = 0 }, Slots(vm));
        vm.Update(At(Day + Hour + 5 * Minute,
            new[] { Nic("C", (long)(Day + Hour + 5 * Minute) * 1_000), Nic(NicA, 3_600_000) }), NoVirtual);
        Assert.Equal(new Dictionary<string, int> { ["C"] = 0, [NicA] = 1 }, Slots(vm));
        Assert.Equal(new ThroughputRate(0, 0), vm.LatestRate(NicA));
    }

    [Fact]
    public void NicReturningWithinTwentyFourHours_KeepsItsColor_AcrossAnUnmeasuredSpan_AndShowsARealZero()
    {
        using ThroughputViewModel vm = MinuteFed();
        Run(vm, 0, Hour, NicA, NicB);

        // The rows disappear for two hours — well inside the 24-hour history, so no
        // color is released — and the span itself is unmeasured, not 0 bps.
        for (int t = Hour + Minute; t <= 3 * Hour; t += Minute)
            vm.Update(At(t, Array.Empty<NicStatistics>()), NoVirtual);
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));
        Assert.Equal("Not measured", vm.TotalReceivedText);
        Assert.Equal("Not measured", vm.Legend.Single(l => l.Name == NicB).RateText);

        // A comes back with its counters unchanged: the first interval only re-establishes them.
        vm.Update(At(3 * Hour + Minute, new[] { Nic(NicA, 3_600_000) }), NoVirtual);
        Assert.Equal("Not measured", vm.TotalReceivedText);
        vm.Update(At(3 * Hour + 2 * Minute, new[] { Nic(NicA, 3_600_000) }), NoVirtual);

        // Same colors as before the span; the resumed zero is a measurement, not missing data.
        Assert.Equal(new Dictionary<string, int> { [NicA] = 0, [NicB] = 1 }, Slots(vm));
        Assert.Equal(new ThroughputRate(0, 0), vm.LatestRate(NicA));
        Assert.Equal("0 bps", vm.TotalReceivedText);

        // The line broke across the span and resumed at zero: the largest segment gap
        // is the span itself (2 h of a 24 h range), not the per-bucket jitter.
        ChartSeries aLine = Line(vm.ReceivedChart, 0);
        Assert.True(MaxSegmentGap(aLine) > 0.05);
        Assert.Equal(0.0, aLine.Segments[^1][^1].Y);
    }
}
