using MultiLAN.Presentation.Throughput;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>Measured intervals that cross the bucket boundaries of the long ranges (VELO-161).</summary>
public sealed class ThroughputHistoryBucketTests
{
    private const string NicA = "A", NicB = "B";
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1); // 5-second buckets

    /// <summary>An interval from..to; a null rate = not measured. The total needs both NICs.</summary>
    private static ThroughputSample Interval(double from, double to, double? a, double? b = 0)
    {
        var nics = new Dictionary<string, ThroughputRate>();
        if (a is { } x) nics[NicA] = new ThroughputRate(x, 2 * x);
        if (b is { } y) nics[NicB] = new ThroughputRate(y, 2 * y);
        ThroughputRate? total = a + b is { } sum ? new ThroughputRate(sum, 2 * sum) : null;
        return new ThroughputSample(TimeSpan.FromSeconds(to), total, nics) { Duration = TimeSpan.FromSeconds(to - from) };
    }

    private static ThroughputSample Unmeasured(double t)
        => new(TimeSpan.FromSeconds(t), null, new Dictionary<string, ThroughputRate>());

    private static ThroughputHistory History(params ThroughputSample[] samples)
    {
        var history = new ThroughputHistory();
        foreach (ThroughputSample sample in samples) history.Add(sample);
        return history;
    }

    private static void AssertPoint(ThroughputSample point, double time, double measuredSeconds, double? total)
    {
        Assert.Equal(time, point.Time.TotalSeconds, 6);
        Assert.Equal(measuredSeconds, point.Duration.TotalSeconds, 6);
        Assert.Equal(total.HasValue, point.Total.HasValue);
        if (total is not { } rate) return;
        Assert.Equal(rate, point.Total!.Value.ReceivedBitsPerSecond, 6);
        Assert.Equal(2 * rate, point.Total!.Value.SentBitsPerSecond, 6);
    }

    [Fact]
    public void IntervalCrossingABoundary_IsWeightedByItsOverlapWithEachBucket()
    {
        IReadOnlyList<ThroughputSample> points = History(Interval(1, 4, 10), Interval(4, 6, 50)).For(OneHour);

        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 4, 20); // (3 × 10 + 1 × 50) / 4; the first second was not observed
        AssertPoint(points[1], 6, 1, 50);
        Assert.Equal(20, points[0].PerNic[NicA].ReceivedBitsPerSecond, 6);
        Assert.All(points, p => Assert.False(p.IsTotalPartial));
    }

    [Fact]
    public void IntervalCrossingSeveralBoundaries_ReachesEveryBucketItCovers()
    {
        IReadOnlyList<ThroughputSample> points = History(Interval(0, 3, 10), Interval(3, 17, 60)).For(OneHour);

        Assert.Equal(4, points.Count);
        AssertPoint(points[0], 5, 5, 30); // (3 × 10 + 2 × 60) / 5
        AssertPoint(points[1], 10, 5, 60);
        AssertPoint(points[2], 15, 5, 60);
        AssertPoint(points[3], 17, 2, 60);
    }

    [Fact]
    public void IntervalEndingOnABoundary_CountsOnlyInTheBucketBeforeIt()
    {
        ThroughputHistory history = History(Interval(0, 5, 10));
        AssertPoint(Assert.Single(history.For(OneHour)), 5, 5, 10);

        history.Add(Interval(5, 10, 30));
        IReadOnlyList<ThroughputSample> points = history.For(OneHour);
        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 5, 10);
        AssertPoint(points[1], 10, 5, 30);
    }

    [Fact]
    public void MissingSampleEndingOnABoundary_MarksOnlyTheBucketBeforeIt()
    {
        IReadOnlyList<ThroughputSample> points = History(Interval(0, 4, 10), Unmeasured(5), Interval(5, 10, 30)).For(OneHour);

        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 4, 10); // not diluted to 8
        Assert.True(points[0].IsTotalPartial);
        AssertPoint(points[1], 10, 5, 30);
        Assert.False(points[1].IsTotalPartial);
    }

    [Fact]
    public void MissingTimeCrossingABoundary_MarksBothBucketsPartial()
    {
        IReadOnlyList<ThroughputSample> points = History(Interval(0, 4, 10), Unmeasured(6), Interval(6, 10, 30)).For(OneHour);

        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 4, 10);
        AssertPoint(points[1], 10, 4, 30);
        Assert.All(points, p => Assert.True(p.IsTotalPartial));
        Assert.All(points, p => Assert.Equal(new[] { NicA, NicB }, p.PartialNics.Order()));
    }

    [Fact]
    public void NicMissingFromACrossingInterval_LeavesItAndTheTotalPartial_InBothBuckets()
    {
        IReadOnlyList<ThroughputSample> points =
            History(Interval(0, 4, 10, 1), Interval(4, 6, null, 6), Interval(6, 10, 30, 1)).For(OneHour);

        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 5, 11); // the average of the 4 seconds with a total
        AssertPoint(points[1], 10, 5, 31);
        Assert.Equal(10, points[0].PerNic[NicA].ReceivedBitsPerSecond, 6);
        Assert.Equal(30, points[1].PerNic[NicA].ReceivedBitsPerSecond, 6);
        Assert.All(points, p => Assert.Equal(2, p.PerNic[NicB].ReceivedBitsPerSecond, 6)); // (4 × 1 + 1 × 6) / 5
        Assert.All(points, p => Assert.True(p.IsTotalPartial));
        Assert.All(points, p => Assert.Equal(new[] { NicA }, p.PartialNics));
    }

    [Fact]
    public void LongGap_CreatesNoBucketsForTheMissingTime_AndNoZeros()
    {
        IReadOnlyList<ThroughputSample> points =
            History(Interval(0, 4, 10), Unmeasured(1801), Interval(1801, 1807, 30)).For(OneHour);

        Assert.Equal(3, points.Count);
        AssertPoint(points[0], 5, 4, 10);
        AssertPoint(points[1], 1805, 4, 30);
        AssertPoint(points[2], 1807, 2, 30);
        Assert.Equal(new[] { true, true, false }, points.Select(p => p.IsTotalPartial)); // the line breaks at the gap
    }

    [Fact]
    public void GapLongerThanTheRange_LeavesOnlyTheNewestPoint()
    {
        ThroughputHistory history = History(Interval(0, 4, 10), Unmeasured(30 * 3600 + 1));
        foreach (double hours in new double[] { 1, 6, 24 })
            AssertPoint(Assert.Single(history.For(TimeSpan.FromHours(hours))), 30 * 3600 + 1, 0, null);
    }

    [Fact]
    public void IntervalLongerThanEveryRange_StaysWithinTheHistoryLimit()
    {
        const double end = 100 * 3600 + 1;
        ThroughputHistory history = History(Interval(0, end, 10));
        foreach (double hours in new double[] { 1, 6, 24 })
        {
            IReadOnlyList<ThroughputSample> points = history.For(TimeSpan.FromHours(hours));
            Assert.InRange(points.Count, ThroughputHistory.BucketsPerRange, ThroughputHistory.BucketsPerRange + 2);
            Assert.True(points[0].Time.TotalSeconds >= end - hours * 3600);
            Assert.Equal(end, points[^1].Time.TotalSeconds);
        }
    }

    [Fact]
    public void ClockDifference_DoesNotCountTheSameTimeTwice()
    {
        // The service's clock measured 1.2 s for an interval that took 1 s here.
        IReadOnlyList<ThroughputSample> points = History(Interval(0, 5.1, 10), Interval(4.9, 6.1, 30)).For(OneHour);

        Assert.Equal(2, points.Count);
        AssertPoint(points[0], 5, 5, 10);
        AssertPoint(points[1], 6.1, 1.1, (0.1 * 10 + 1 * 30) / 1.1);
    }

    [Fact]
    public void ShortRanges_KeepTheIndividualSamplesUnsplit()
    {
        ThroughputSample[] samples = { Interval(1, 4, 10), Interval(4, 6, 50), Unmeasured(7), Interval(7, 17, 20) };
        ThroughputHistory history = History(samples);
        Assert.Equal(samples, history.Raw);
        Assert.Equal(samples, history.For(ThroughputHistory.RawRetention));
    }
}
