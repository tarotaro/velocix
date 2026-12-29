using MultiLAN.Core.Benchmark;
using Xunit;

namespace MultiLAN.Core.Tests;

public class IntervalPeaksTests
{
    [Fact]
    public void AsynchronousNicPeaksUseActualWidthsAndSharedIntervalTotals()
    {
        var up = new IntervalPeaks();
        var down = new IntervalPeaks();
        var first = TimeSpan.FromMilliseconds(250);
        up.Observe(first, [("A", 250_000), ("B", 125_000)]);
        down.Observe(first, [("A", 125_000), ("B", 0)]);
        var second = TimeSpan.FromMilliseconds(750);
        up.Observe(second, [("A", 250_000), ("B", 750_000)]);
        down.Observe(second, [("A", 125_000), ("B", 125_000)]);

        Assert.Equal(8, up.ForNic("A"));
        Assert.Equal(10, up.ForNic("B"));
        Assert.Equal(12, up.Total);
        Assert.Equal(4, down.Total);
    }

    [Fact]
    public void ShortWindowsAndUnconnectedNicsHaveNoPeak()
    {
        var peaks = new IntervalPeaks();
        peaks.Observe(TimeSpan.FromMilliseconds(200), [("idle", 0)]);
        Assert.Null(peaks.Total);
        peaks.Observe(TimeSpan.FromMilliseconds(250), [("absent", null), ("idle", 0)]);
        Assert.Null(peaks.ForNic("absent"));
        Assert.Equal(0, peaks.ForNic("idle"));
        Assert.Equal(0, peaks.Total);
    }
}
