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
}
