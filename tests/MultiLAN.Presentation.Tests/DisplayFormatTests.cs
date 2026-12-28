using MultiLAN.Presentation.Formatting;
using Xunit;

namespace MultiLAN.Presentation.Tests;

public sealed class DisplayFormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1.00 KB")]
    [InlineData(1_572_864, "1.50 MB")]
    [InlineData(2_147_483_648, "2.00 GB")]
    public void Bytes_ScalesBinary(long bytes, string expected)
        => Assert.Equal(expected, DisplayFormat.Bytes(bytes));

    [Fact]
    public void Bytes_Negative_ShowsDash()
        => Assert.Equal("—", DisplayFormat.Bytes(-1));

    [Theory]
    [InlineData(0, "0 bps")]
    [InlineData(1_000_000, "1 Mbps")]
    [InlineData(2_500_000_000, "2.5 Gbps")]
    [InlineData(1_000_000_000, "1 Gbps")]
    public void LinkSpeed_ScalesDecimal(long bps, string expected)
        => Assert.Equal(expected, DisplayFormat.LinkSpeedBitsPerSecondOrNull(bps));

    [Fact]
    public void LinkSpeed_Unknown_ReturnsNull()
        => Assert.Null(DisplayFormat.LinkSpeedBitsPerSecondOrNull(-1));

    /// <summary>
    /// VELO-183 composite inputs: null / insufficient samples stay unmeasured, zero and
    /// positive values keep rendering, and a negative average — including the negative
    /// smallest unit — is an impossible measurement and must count as unmeasured.
    /// </summary>
    public static TheoryData<TimeSpan?, int, string?> TcpRttInputs() => new()
    {
        // null average / insufficient or invalid sample count → not measured (unchanged)
        { null, 0, null },
        { null, 5, null },
        { TimeSpan.Zero, 0, null },
        { TimeSpan.FromMilliseconds(3), 0, null },
        { TimeSpan.FromMilliseconds(3), -1, null },
        // zero and positive averages keep their measured rendering (unchanged)
        { TimeSpan.Zero, 3, "0.00 ms (n=3)" },
        { TimeSpan.FromMilliseconds(1.25), 4, "1.25 ms (n=4)" },
        { TimeSpan.FromMilliseconds(77), 1, "77.00 ms (n=1)" },
        // negative averages → not measured, never a negative number (VELO-183)
        { TimeSpan.FromTicks(-1), 1, null },
        { TimeSpan.FromMilliseconds(-0.5), 2, null },
        { TimeSpan.FromSeconds(-1), 3, null },
        { TimeSpan.MinValue, 1, null },
    };

    [Theory]
    [MemberData(nameof(TcpRttInputs))]
    public void TcpRtt_NegativeIsNotMeasured_ZeroAndPositiveKeepRendering(TimeSpan? average, int samples, string? expected)
        => Assert.Equal(expected, DisplayFormat.TcpRttOrNull(average, samples));
}
